using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;
using PrimitiveType = Poly.DomainModeling.Ontology.PrimitiveType;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Analysis;

/// <summary>How a contract-event subscriber resolves the receiver entities it applies to.</summary>
public enum ContractEventReceiverScope {
    /// <summary>The handler touches no receiver; it runs payload validation without loading a row.</summary>
    Stateless,
    /// <summary>The handler applies to every existing instance of its entity because the bind declares <c>broadcast</c>.</summary>
    Broadcast,
    /// <summary>The handler applies only to instances whose entity property matches a payload field.</summary>
    Filtered,
    /// <summary>
    /// A stateful handler with no explicit receiver binding, no inline receiver filter, and no explicit
    /// <c>broadcast</c>. Analysis fails closed instead of guessing a receiver.
    /// </summary>
    Unidentified,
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
/// surface and the subscriber action body. Receiver filters come only from an explicit binding
/// <c>where ReceiverProperty == param.PayloadField</c> clause and top-level AND-parts of the handler
/// action's own inline require guards, where one side is a payload member access rooted at the
/// binding payload parameter and the other is a simple scalar entity property; nothing is inferred
/// from if/else effects, or/not subexpressions, quantifier bodies, match arms, assignment values,
/// invoked actions, a name match, or the producer aggregate id. Stage variants keep only the inline
/// filters present in every variant. A stateful handler with explicit <c>broadcast</c> is Broadcast,
/// otherwise with filters it is Filtered, otherwise it is Unidentified (never an inferred broadcast).
/// Invoked same-domain actions are followed best-effort when the payload (or a top-level payload
/// member) is forwarded to them for payload use only.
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
        var parameterName = binding.LocalParameterName;
        foreach (var variant in actionVariants) {
            if (!variant.Parameters.Any(parameter =>
                    string.Equals(parameter.Name, parameterName, StringComparison.Ordinal)))
                throw new InvalidOperationException(
                    $"Action '{variant.Name}' has no payload parameter '{parameterName}' for binding '{binding.Name}'.");
        }

        var fields = BuildPayloadFields(consumerDomain, contract, endpoint, binding);

        var usedSourceMembers = new HashSet<string>(StringComparer.Ordinal);
        var variantFilters = new List<IReadOnlyList<ContractEventReceiverFilter>>();
        foreach (var variant in actionVariants) {
            var payloadParameters = new Dictionary<string, string?>(StringComparer.Ordinal) {
                [parameterName] = null,
            };
            var collector = new PayloadUseCollector(consumerDomain, targetEntity, fields);
            collector.WalkAction(variant, payloadParameters);
            usedSourceMembers.UnionWith(collector.UsedSourceMembers);
            variantFilters.Add(collector.CollectReceiverFilters(variant, payloadParameters, parameterName));
        }
        var inlineFilters = IntersectReceiverFilters(variantFilters);
        var receiverFilters = new List<ContractEventReceiverFilter>();
        if (!string.IsNullOrWhiteSpace(binding.ReceiverProperty)
            && !string.IsNullOrWhiteSpace(binding.ReceiverPayloadField)
            && TryFindPayloadField(fields, binding.ReceiverPayloadField, out var explicitField))
            receiverFilters.Add(new ContractEventReceiverFilter(binding.ReceiverProperty, explicitField.DomainName));
        foreach (var filter in inlineFilters) {
            if (!receiverFilters.Any(existing =>
                    string.Equals(existing.EntityPropertyName, filter.EntityPropertyName, StringComparison.Ordinal)
                    && string.Equals(existing.PayloadMemberName, filter.PayloadMemberName, StringComparison.Ordinal)))
                receiverFilters.Add(filter);
        }

        var usedFields = new List<ContractEventPayloadField>();
        foreach (var field in fields) {
            if (usedSourceMembers.Contains(field.SourceMemberName))
                usedFields.Add(field);
        }
        // The field lookup already normalized each filter payload member to the local domain name;
        // collect the matching fields so a filter-only field is still carried by the DTO.
        var filterMembers = receiverFilters
            .Select(filter => filter.PayloadMemberName)
            .ToHashSet(StringComparer.Ordinal);
        var dtoFields = new List<ContractEventPayloadField>();
        foreach (var field in fields) {
            if (usedSourceMembers.Contains(field.SourceMemberName)
                || filterMembers.Contains(field.DomainName))
                dtoFields.Add(field);
        }

        var isStateless = actionVariants.All(action =>
            StatelessActionFacts.IsStateless(consumerDomain, targetEntity, action));
        var scope = isStateless
            ? ContractEventReceiverScope.Stateless
            : binding.Broadcast
                ? ContractEventReceiverScope.Broadcast
                : receiverFilters.Count > 0
                    ? ContractEventReceiverScope.Filtered
                    : ContractEventReceiverScope.Unidentified;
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
            receiverFilters);
    }

    private static IReadOnlyList<ContractEventReceiverFilter> IntersectReceiverFilters(
        IReadOnlyList<IReadOnlyList<ContractEventReceiverFilter>> variantFilters) {
        if (variantFilters.Count == 0)
            return [];
        var intersection = variantFilters[0].ToList();
        for (var index = 1; index < variantFilters.Count && intersection.Count > 0; index++) {
            var keys = variantFilters[index]
                .Select(FilterKey)
                .ToHashSet(StringComparer.Ordinal);
            intersection.RemoveAll(filter => !keys.Contains(FilterKey(filter)));
        }
        return intersection;
    }

    private static string FilterKey(ContractEventReceiverFilter filter) =>
        $"{filter.EntityPropertyName}\u001f{filter.PayloadMemberName}";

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

    /// <summary>
    /// True when <paramref name="name"/> is a simple scalar property of <paramref name="targetEntity"/>:
    /// declared as a property, not a navigation, and typed as neither a value type nor an entity.
    /// </summary>
    internal static bool IsScalarReceiverProperty(Domain domain, Entity targetEntity, string name) {
        var property = targetEntity.Properties.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, name, StringComparison.Ordinal));
        if (property is null)
            return false;
        if (targetEntity.Navigations.Any(navigation =>
                string.Equals(navigation.Name, name, StringComparison.Ordinal)))
            return false;
        if (domain.Types.OfType<ValueType>().Any(valueType =>
                string.Equals(valueType.Name, property.Type.TypeName, StringComparison.Ordinal)))
            return false;
        return !domain.Types.OfType<Entity>().Any(entity =>
            string.Equals(entity.Name, property.Type.TypeName, StringComparison.Ordinal));
    }

    private sealed class PayloadUseCollector {
        private readonly Domain _domain;
        private readonly Entity _targetEntity;
        private readonly Dictionary<string, ContractEventPayloadField> _byDomainName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ContractEventPayloadField> _byMemberName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ContractEventPayloadField> _bySourceName = new(StringComparer.Ordinal);
        private readonly HashSet<string> _visitedForwarding = new(StringComparer.Ordinal);

        public HashSet<string> UsedSourceMembers { get; } = new(StringComparer.Ordinal);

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

        public IReadOnlyList<ContractEventReceiverFilter> CollectReceiverFilters(
            Action action,
            IReadOnlyDictionary<string, string?> payloadParameters,
            string payloadParameterName) {
            var filters = new List<ContractEventReceiverFilter>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var policy in action.Policies) {
                if (!policy.IsInlineGuard)
                    continue;
                CollectFilterParts(policy.Expression, payloadParameters, payloadParameterName, filters, keys);
            }
            return filters;
        }

        private void CollectFilterParts(
            DomainExpression expression,
            IReadOnlyDictionary<string, string?> payloadParameters,
            string payloadParameterName,
            List<ContractEventReceiverFilter> filters,
            HashSet<string> keys) {
            if (expression is And and) {
                CollectFilterParts(and.Left, payloadParameters, payloadParameterName, filters, keys);
                CollectFilterParts(and.Right, payloadParameters, payloadParameterName, filters, keys);
                return;
            }
            if (expression is Comparison { Kind: ComparisonKind.Equal } comparison)
                TryAddReceiverFilter(comparison, payloadParameters, payloadParameterName, filters, keys);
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

        private void TryAddReceiverFilter(
            Comparison comparison,
            IReadOnlyDictionary<string, string?> payloadParameters,
            string payloadParameterName,
            List<ContractEventReceiverFilter> filters,
            HashSet<string> keys) {
            if (TryDirectPayloadField(comparison.Left, payloadParameters, payloadParameterName, out var leftField)
                && comparison.Right is PropertyAccess leftProperty
                && IsScalarEntityProperty(leftProperty.Name)) {
                AddFilter(leftProperty.Name, leftField, filters, keys);
                return;
            }
            if (TryDirectPayloadField(comparison.Right, payloadParameters, payloadParameterName, out var rightField)
                && comparison.Left is PropertyAccess rightProperty
                && IsScalarEntityProperty(rightProperty.Name)) {
                AddFilter(rightProperty.Name, rightField, filters, keys);
            }
        }

        private bool TryDirectPayloadField(
            DomainExpression expression,
            IReadOnlyDictionary<string, string?> payloadParameters,
            string payloadParameterName,
            out ContractEventPayloadField field) {
            field = null!;
            if (expression is not MemberAccess)
                return false;
            if (!TryPayloadChain(expression, out var parameterName, out var topMember)
                || !string.Equals(parameterName, payloadParameterName, StringComparison.Ordinal))
                return false;
            if (!payloadParameters.TryGetValue(parameterName, out var forwarded) || forwarded is not null)
                return false;
            return TryFindField(topMember, out field);
        }

        private static void AddFilter(
            string entityPropertyName,
            ContractEventPayloadField field,
            List<ContractEventReceiverFilter> filters,
            HashSet<string> keys) {
            var key = $"{entityPropertyName}\u001f{field.DomainName}";
            if (!keys.Add(key))
                return;
            filters.Add(new ContractEventReceiverFilter(entityPropertyName, field.DomainName));
        }

        private bool IsScalarEntityProperty(string name) =>
            IsScalarReceiverProperty(_domain, _targetEntity, name);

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