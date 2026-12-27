using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Analysis;

/// <summary>How a contract-event subscriber resolves the receiver entities it applies to.</summary>
public enum ContractEventReceiverScope {
    /// <summary>The handler touches no receiver; it runs payload validation without loading a row.</summary>
    Stateless,
    /// <summary>The handler applies to every existing instance of its entity.</summary>
    AllInstances,
    /// <summary>The handler applies only to instances whose entity property matches a payload field.</summary>
    Filtered,
}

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

/// <summary>One declared equality correlation from an entity scalar property to a payload field.</summary>
public sealed record ContractEventReceiverFilter(
    string EntityPropertyName,
    string PayloadMemberName);

/// <summary>
/// The shared event-subscriber analysis: which payload fields the subscriber uses, which declared
/// entity properties correlate to payload fields, and how the receiver is resolved.
/// </summary>
public sealed record ContractEventSubscriberPlan(
    string ContractName,
    string ProducerDomainName,
    string EventName,
    string PayloadTypeName,
    string PayloadParameterName,
    bool IsStateless,
    ContractEventReceiverScope ReceiverScope,
    IReadOnlyList<ContractEventPayloadField> Fields,
    IReadOnlyList<ContractEventPayloadField> UsedFields,
    IReadOnlyList<ContractEventReceiverFilter> ReceiverFilters);

/// <summary>
/// Derives the subscriber's minimal payload-field set and receiver scope from the declared contract
/// surface and the subscriber action body. Receiver filters come only from explicit equality
/// comparisons between a payload member and an entity scalar property; nothing is inferred from a
/// name match or from the producer aggregate id. Invoked same-domain actions are followed best-effort
/// when the payload (or a top-level payload member) is forwarded to them.
/// </summary>
public static class ContractEventSubscriberAnalysis {
    /// <summary>Analyzes one subscriber action variant.</summary>
    public static ContractEventSubscriberPlan Analyze(
        Domain consumerDomain, ContractBinding binding, Entity targetEntity, Action targetAction) {
        ArgumentNullException.ThrowIfNull(targetAction);
        return Analyze(consumerDomain, binding, targetEntity, [targetAction]);
    }

    /// <summary>Analyzes every action variant bound to the event, unioning their payload use and filters.</summary>
    public static ContractEventSubscriberPlan Analyze(
        Domain consumerDomain,
        ContractBinding binding,
        Entity targetEntity,
        IReadOnlyList<Action> actionVariants) {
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
        var payload = FindValueType(consumerDomain, contract, endpoint.PayloadType.TypeName)
            ?? throw new InvalidOperationException(
                $"Contract '{contract.Name}' event '{endpoint.Name}' payload type '{endpoint.PayloadType.TypeName}' was not found.");
        var parameterName = binding.LocalParameterName;
        foreach (var variant in actionVariants) {
            if (!variant.Parameters.Any(parameter =>
                    string.Equals(parameter.Name, parameterName, StringComparison.Ordinal)))
                throw new InvalidOperationException(
                    $"Action '{variant.Name}' has no payload parameter '{parameterName}' for binding '{binding.Name}'.");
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

        var collector = new PayloadUseCollector(consumerDomain, targetEntity, fields);
        foreach (var variant in actionVariants)
            collector.WalkAction(variant, new Dictionary<string, string?>(StringComparer.Ordinal) {
                [parameterName] = null,
            });

        var usedFields = new List<ContractEventPayloadField>();
        foreach (var field in fields) {
            if (collector.UsedSourceMembers.Contains(field.SourceMemberName))
                usedFields.Add(field);
        }
        // The field lookup already normalized each filter payload member to the local domain name;
        // collect the matching fields so a filter-only field is still carried by the DTO.
        var filterMembers = collector.FilterPayloadMembers;
        var dtoFields = new List<ContractEventPayloadField>();
        foreach (var field in fields) {
            if (collector.UsedSourceMembers.Contains(field.SourceMemberName)
                || filterMembers.Contains(field.DomainName))
                dtoFields.Add(field);
        }

        var isStateless = actionVariants.All(action =>
            StatelessActionFacts.IsStateless(consumerDomain, targetEntity, action));
        var scope = isStateless
            ? ContractEventReceiverScope.Stateless
            : collector.ReceiverFilters.Count > 0
                ? ContractEventReceiverScope.Filtered
                : ContractEventReceiverScope.AllInstances;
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
            scope,
            dtoFields,
            usedFields,
            collector.ReceiverFilters);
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

    private sealed class PayloadUseCollector {
        private readonly Domain _domain;
        private readonly Entity _targetEntity;
        private readonly Dictionary<string, ContractEventPayloadField> _byDomainName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ContractEventPayloadField> _byMemberName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ContractEventPayloadField> _bySourceName = new(StringComparer.Ordinal);
        private readonly HashSet<string> _visitedForwarding = new(StringComparer.Ordinal);
        private readonly HashSet<string> _filterKeys = new(StringComparer.Ordinal);

        public HashSet<string> UsedSourceMembers { get; } = new(StringComparer.Ordinal);
        public List<ContractEventReceiverFilter> ReceiverFilters { get; } = [];
        public HashSet<string> FilterPayloadMembers { get; } = new(StringComparer.Ordinal);

        public PayloadUseCollector(Domain domain, Entity targetEntity, IReadOnlyList<ContractEventPayloadField> fields) {
            _domain = domain;
            _targetEntity = targetEntity;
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
            if (expression is Comparison { Kind: ComparisonKind.Equal } comparison)
                TryAddReceiverFilter(comparison, payloadParameters);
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

        private void TryAddReceiverFilter(
            Comparison comparison,
            IReadOnlyDictionary<string, string?> payloadParameters) {
            if (TryDirectPayloadField(comparison.Left, payloadParameters, out var leftField)
                && comparison.Right is PropertyAccess leftProperty
                && IsScalarEntityProperty(leftProperty.Name)) {
                AddFilter(leftProperty.Name, leftField);
                return;
            }
            if (TryDirectPayloadField(comparison.Right, payloadParameters, out var rightField)
                && comparison.Left is PropertyAccess rightProperty
                && IsScalarEntityProperty(rightProperty.Name)) {
                AddFilter(rightProperty.Name, rightField);
            }
        }

        private bool TryDirectPayloadField(
            DomainExpression expression,
            IReadOnlyDictionary<string, string?> payloadParameters,
            out ContractEventPayloadField field) {
            field = null!;
            if (expression is not MemberAccess { } member
                || !TryParameterName(member.Target, out var parameterName))
                return false;
            if (!payloadParameters.TryGetValue(parameterName, out var forwarded) || forwarded is not null)
                return false;
            return TryFindField(member.MemberName, out field);
        }

        private void AddFilter(string entityPropertyName, ContractEventPayloadField field) {
            var key = $"{entityPropertyName}:{field.DomainName}";
            if (!_filterKeys.Add(key))
                return;
            ReceiverFilters.Add(new ContractEventReceiverFilter(entityPropertyName, field.DomainName));
            FilterPayloadMembers.Add(field.DomainName);
        }

        private bool IsScalarEntityProperty(string name) {
            var property = _targetEntity.Properties.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, name, StringComparison.Ordinal));
            if (property is null)
                return false;
            if (_targetEntity.Navigations.Any(navigation =>
                    string.Equals(navigation.Name, name, StringComparison.Ordinal)))
                return false;
            return !_domain.Types.OfType<Entity>().Any(entity =>
                string.Equals(entity.Name, property.Type.TypeName, StringComparison.Ordinal));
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