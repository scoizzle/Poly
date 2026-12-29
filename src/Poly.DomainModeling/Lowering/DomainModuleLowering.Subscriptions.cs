using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;
using Syntactic = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation;

namespace Poly.DomainModeling.Lowering;

// Subscriber-only subscription plan: producer hook interfaces/dispatch and the consumer's
// per-subscription effect method.
public sealed partial class DomainModuleLowering {
    internal sealed record ResolvedSubscriptionField(
        string Name,
        string TypeName,
        bool IsOptional,
        bool IsEnum);

    internal static IReadOnlyList<SubscriptionHook> SubscriptionHooksForDomain(Domain domain) {
        var hooks = RuntimeAnalysisCache.BoundSession(domain)?.Options.SubscriptionHooks;
        if (hooks is null || hooks.Count == 0)
            return [];
        return [.. hooks
            .Where(hook => string.Equals(hook.ProducerDomainName, domain.Name, StringComparison.Ordinal))
            .OrderBy(hook => SubscriptionHookFacts.InterfaceName(hook), StringComparer.Ordinal)
            .ThenBy(hook => hook.SubscriptionId, StringComparer.Ordinal)];
    }

    internal static IReadOnlyList<SubscriptionHook> SubscriptionHooksForEntity(Domain domain, Entity entity) =>
        [.. SubscriptionHooksForDomain(domain)
            .Where(hook => string.Equals(hook.ProducerEntityName, entity.Name, StringComparison.Ordinal))];

    /// <summary>True when this entity produces at least one subscriber-only subscription hook.</summary>
    public static bool EntityHasSubscriptionHooks(Domain domain, Entity entity) =>
        SubscriptionHooksForEntity(domain, entity).Count > 0;

    private static IReadOnlyList<SubscriptionHook> SubscriptionHooksForAction(
        IReadOnlyList<SubscriptionHook> hooks, Action action) =>
        SubscriptionHooksForAction(hooks, action.Name, [action]);

    private static IReadOnlyList<SubscriptionHook> SubscriptionHooksForAction(
        IReadOnlyList<SubscriptionHook> hooks, string actionName, IReadOnlyList<Action> variants) =>
        [.. hooks.Where(hook =>
            (hook.ObservableKind == SubscriptionObservableKind.Action
                && string.Equals(hook.ObservableName, actionName, StringComparison.Ordinal))
            || (hook.ObservableKind == SubscriptionObservableKind.Stage
                && variants.Any(variant => ActionReachesStage(variant, hook.ObservableName))))];

    private static IReadOnlyList<SubscriptionHook> SubscriptionHooksForCreate(
        IReadOnlyList<SubscriptionHook> hooks, Entity entity) =>
        entity.InitialStage is { } initial
            ? [.. hooks.Where(hook =>
                hook.ObservableKind == SubscriptionObservableKind.Stage
                && string.Equals(hook.ObservableName, initial.Name, StringComparison.Ordinal))]
            : [];

    /// <summary>True when creating this entity fires at least one subscriber-only subscription hook.</summary>
    public static bool EntityCreateDispatchesSubscriptionHook(Domain domain, Entity entity) =>
        SubscriptionHooksForCreate(SubscriptionHooksForEntity(domain, entity), entity).Count > 0;

    /// <summary>
    /// True when lowering dispatches at least one subscriber-only subscription hook from this
    /// action on this entity.
    /// </summary>
    public static bool ActionDispatchesSubscriptionHook(Domain domain, Entity entity, string actionName) {
        var hooks = SubscriptionHooksForEntity(domain, entity);
        if (hooks.Count == 0)
            return false;
        var variants = new List<Action>();
        foreach (var action in entity.Actions)
            if (string.Equals(action.Name, actionName, StringComparison.Ordinal))
                variants.Add(action);
        foreach (var stage in entity.Stages)
            foreach (var action in stage.Actions)
                if (string.Equals(action.Name, actionName, StringComparison.Ordinal))
                    variants.Add(action);
        return variants.Count > 0 && SubscriptionHooksForAction(hooks, actionName, variants).Count > 0;
    }

    internal static TypeDefinitionNode BuildSubscriptionHookInterface(
        Domain domain, INodeMetadataProvider metadata, SubscriptionHook hook) {
        var parameters = new List<Parameter> {
            new("aggregateId", TypeReference.To(typeof(string))),
            new("version", TypeReference.To(typeof(long))),
        };
        for (var index = 0; index < hook.CarriedFields.Count; index++) {
            var field = hook.CarriedFields[index];
            parameters.Add(new Parameter(
                SubscriptionHookFacts.CarriedParameterName(index),
                MapSubscriptionHookFieldType(domain, metadata, field)));
        }
        return new TypeDefinitionNode(
            SubscriptionHookFacts.InterfaceName(hook),
            Form: TypeDeclarationForm.Interface,
            Methods: [
                new MethodDefinitionNode(
                    SubscriptionHookFacts.HandlerMethodName,
                    new NamedTypeReference("DomainResult"),
                    Parameters: parameters),
            ]);
    }

    private static Node MapSubscriptionHookFieldType(
        Domain domain, INodeMetadataProvider metadata, SubscriptionHookField field) {
        var mapped = MapDomainTypeRef(new DomainTypeReference(field.TypeName), domain, metadata);
        return field.IsOptional ? new OptionalTypeReference(mapped) : mapped;
    }

    private static Node MapSubscriptionHookFieldType(
        Domain domain, INodeMetadataProvider metadata, ResolvedSubscriptionField field) {
        var mapped = MapDomainTypeRef(new DomainTypeReference(field.TypeName), domain, metadata);
        return field.IsOptional ? new OptionalTypeReference(mapped) : mapped;
    }

    internal static IReadOnlyList<ResolvedSubscriptionField> ResolveSubscriptionCarriedFields(
        Domain domain, INodeMetadataProvider metadata, SubscriptionPlanEntry entry) {
        var result = new List<ResolvedSubscriptionField>();
        foreach (var name in entry.CarriedFields) {
            if (TryResolveLocalCarriedField(domain, metadata, entry, name, out var local)) {
                result.Add(local);
                continue;
            }
            if (TryResolveContractCarriedField(domain, entry, name, out var contractField)) {
                result.Add(contractField);
                continue;
            }
            throw new InvalidOperationException(
                $"Subscription '{entry.SubscriptionId}' carried field '{name}' on '{entry.ProducerDomainName}.{entry.ProducerEntityName}' "
                + "does not resolve to a producer property or imported contract field.");
        }
        return result;
    }

    private static bool TryResolveLocalCarriedField(
        Domain domain, INodeMetadataProvider metadata, SubscriptionPlanEntry entry, string name, out ResolvedSubscriptionField field) {
        field = null!;
        if (!string.Equals(entry.ProducerDomainName, domain.Name, StringComparison.Ordinal))
            return false;
        var producer = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
            string.Equals(entity.Name, entry.ProducerEntityName, StringComparison.Ordinal));
        if (producer is null
            || !DirectRelationshipFacts.TryGetProperty(domain, producer, name, metadata, out var property))
            return false;
        field = new ResolvedSubscriptionField(
            property.Name,
            property.Type.TypeName,
            property.Constraints.OfType<OptionalConstraint>().Any(),
            TryResolveEnumType(domain, metadata, property.Type.TypeName, out _));
        return true;
    }

    private static bool TryResolveContractCarriedField(
        Domain domain, SubscriptionPlanEntry entry, string name, out ResolvedSubscriptionField field) {
        field = null!;
        foreach (var contract in domain.ImportedContracts) {
            if (entry.ProducerContractName is { Length: > 0 } wantedContract
                && !string.Equals(contract.Name, wantedContract, StringComparison.Ordinal)
                && !string.Equals(contract.SourceIdentifier, wantedContract, StringComparison.Ordinal))
                continue;
            var surface = contract.EntitySurfaces.FirstOrDefault(candidate =>
                string.Equals(candidate.Entity, entry.ProducerEntityName, StringComparison.Ordinal));
            var contractField = surface?.Fields.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, name, StringComparison.Ordinal));
            if (contractField is null)
                continue;
            var isEnum = domain.Types.OfType<EnumType>().Any(candidate => candidate.Name == contractField.TypeName)
                || domain.ImportedContracts.Any(candidate =>
                    candidate.Enums.Any(enumType => enumType.Name == contractField.TypeName));
            field = new ResolvedSubscriptionField(
                contractField.Name,
                contractField.TypeName,
                contractField.IsOptional,
                isEnum);
            return true;
        }
        return false;
    }


    /// <summary>
    /// True when a subscriber-only plan entry lowers with carried scalar peer fields alone.
    /// Only scalar peer fields are supported; the peer binder as a whole entity and trigger
    /// action parameters are not lowerable subscription forms.
    /// </summary>
    public static bool SubscriptionPlanEntryLowerable(Domain domain, SubscriptionPlanEntry entry) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.ReceiverKeyPropertyName is null) {
            var consumer = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
                string.Equals(entity.Name, entry.ConsumerEntityName, StringComparison.Ordinal));
            if (consumer is null
                || !consumer.Navigations.Any(navigation =>
                    string.Equals(navigation.Name, entry.RelationshipName, StringComparison.Ordinal)))
                return false;
            var producer = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
                string.Equals(entity.Name, entry.ProducerEntityName, StringComparison.Ordinal));
            var keyName = entry.ProducerKeyPropertyName is { Length: > 0 } declaredKey ? declaredKey : "Id";
            if (producer is null || !DirectRelationshipFacts.TryGetProperty(domain, producer, keyName, null, out _))
                return false;
        }
        var carried = new HashSet<string>(entry.CarriedFields, StringComparer.Ordinal);
        var peerBinding = entry.PeerBinding;
        var relationshipName = entry.RelationshipName;
        bool IsBinderName(string? name) =>
            !string.IsNullOrEmpty(name)
            && (string.Equals(name, peerBinding, StringComparison.Ordinal)
                || string.Equals(name, relationshipName, StringComparison.Ordinal));
        bool Supported(DomainExpression expression) {
            if (expression is RelationshipNavigation navigation && IsBinderName(navigation.RelationshipName)) {
                if (navigation.TargetProperty is PropertyAccess leaf)
                    return carried.Contains(leaf.Name);
                if (navigation.TargetProperty is Comparison comparison
                    && comparison.Left is PropertyAccess pathLeaf
                    && carried.Contains(pathLeaf.Name))
                    return Supported(comparison.Right);
                return false;
            }
            if (expression is MemberAccess member && IsBinderName(PeerBindingRoot(member.Target))) {
                if (member.Target is PropertyAccess or ParameterAccess)
                    return carried.Contains(member.MemberName);
                return false;
            }
            if (expression is PropertyAccess property && IsBinderName(property.Name))
                return false;
            if (expression is ParameterAccess)
                return false;
            foreach (var child in expression.Children.OfType<DomainExpression>()) {
                if (!Supported(child))
                    return false;
            }
            return true;
        }
        bool Walk(Node node) {
            if (node is DomainExpression expression)
                return Supported(expression);
            foreach (var child in node.Children) {
                if (child is not null && !Walk(child))
                    return false;
            }
            return true;
        }
        return entry.Effects.All(effect => Walk(effect));
    }

    private static string? PeerBindingRoot(DomainExpression expression) => expression switch {
        PropertyAccess property => property.Name,
        ParameterAccess parameter => parameter.Name,
        MemberAccess member => PeerBindingRoot(member.Target),
        _ => null,
    };

    internal static void AddSubscriptionPlanHandlers(
        Entity entity,
        Domain domain,
        INodeMetadataProvider metadata,
        EntityStructureMetadata esm,
        string? stageEnumTypeName,
        IReadOnlySet<string>? postTransitionNotifyStages,
        IReadOnlySet<string>? previousStageNotifyStages,
        List<MethodDefinitionNode> methods,
        LoweringProvenance? provenance = null) {
        var plan = metadata.GetMetadata<DomainSubscriptionPlanMetadata>(domain);
        if (plan is null || plan.Entries.Count == 0)
            return;
        foreach (var entry in plan.Entries) {
            if (!string.Equals(entry.ConsumerDomainName, domain.Name, StringComparison.Ordinal)
                || !string.Equals(entry.ConsumerEntityName, entity.Name, StringComparison.Ordinal)
                || !SubscriptionPlanEntryLowerable(domain, entry)
                // A workspace keeps same-domain stage entries on the existing in-process
                // notification path; no duplicate Apply method is lowered for them.
                || (DomainAccess.WorkspaceDomainApi(domain)
                    && entry.ObservableKind == SubscriptionObservableKind.Stage
                    && string.Equals(entry.ProducerDomainName, domain.Name, StringComparison.Ordinal)))
                continue;
            var fields = ResolveSubscriptionCarriedFields(domain, metadata, entry);
            var parameters = new List<Parameter>();
            var peerFields = new Dictionary<string, Node>(StringComparer.Ordinal);
            for (var index = 0; index < fields.Count; index++) {
                var parameterName = SubscriptionHookFacts.CarriedParameterName(index);
                var parameter = new Parameter(
                    parameterName,
                    MapSubscriptionHookFieldType(domain, metadata, fields[index]));
                parameters.Add(parameter);
                peerFields[fields[index].Name] = parameter;
            }
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, Node>>? peerMap = null;
            if (peerFields.Count > 0) {
                var byBinder = new Dictionary<string, IReadOnlyDictionary<string, Node>>(StringComparer.Ordinal);
                if (entry.PeerBinding is { Length: > 0 } peerBinding)
                    byBinder[peerBinding] = peerFields;
                byBinder[entry.RelationshipName] = peerFields;
                peerMap = byBinder;
            }

            Node handlerBody;
            if (entry.Effects.Count > 0) {
                var context = new LoweringContext(
                    new ThisReference(),
                    metadata,
                    domain,
                    EnumPropertyNames: esm.EnumPropertyNames,
                    StageEnumTypeName: stageEnumTypeName,
                    PostTransitionNotifyStages: postTransitionNotifyStages,
                    PreviousStageNotifyStages: previousStageNotifyStages,
                    LifecyclePropertyName: esm.LifecyclePropertyName,
                    LifecycleEnumTypeName: esm.LifecycleEnumTypeName,
                    ActionResultType: new NamedTypeReference("DomainResult")) {
                    PeerFieldParameters = peerMap,
                };
                var effectPass = new EffectLoweringPass(entity, context);
                handlerBody = effectPass.TryLowerVmNode(new CompositeEffect(entry.Effects));
                if (EffectHelpers.HasAutomaticTransitions(entity))
                    handlerBody = Prefixed(
                        [new Invoke(new Member(new ThisReference(), "ClearAutomaticStageChain"))],
                        handlerBody);
            }
            else {
                handlerBody = new Block([]);
            }

            var domainResultType = new NamedTypeReference("DomainResult");
            var methodName = SubscriptionHookFacts.ApplyMethodName(entity, domain, plan.Entries, entry);
            // A subscription write that transitions the receiver into a subscribed stage fires
            // that stage's producer hook, sharing the one new version for this mutation.
            var applyHooks = entry.Effects.Count == 0
                ? []
                : SubscriptionHooksForEntity(domain, entity)
                    .Where(hook => hook.ObservableKind == SubscriptionObservableKind.Stage
                        && EffectsReachStage(entry.Effects, hook.ObservableName))
                    .ToList();
            var dispatch = BuildSubscriptionDispatch(
                domain, entity, action: null, applyHooks, new ThisReference(), domainResultType,
                stageEnumTypeName, $"{entity.Name}.{methodName}", metadata, methods, dispatchName: methodName);

            var stageGate = entry.ConsumerStageName is { Length: > 0 } consumerStage && stageEnumTypeName is not null
                ? new IfStatement(
                    new NotEqual(
                        new Member(new ThisReference(), "CurrentStage"),
                        new Member(new NamedTypeReference(stageEnumTypeName), consumerStage)),
                    new Block([DomainResultSuccess()]))
                : null;

            var bodyNodes = new List<Node>();
            var bodyLocals = new List<Node>();
            bodyNodes.AddRange(dispatch.Prologue);
            if (stageGate is not null)
                bodyNodes.Add(stageGate);
            if (handlerBody is Block effectsBlock) {
                bodyNodes.AddRange(effectsBlock.Nodes);
                bodyLocals.AddRange(effectsBlock.Variables);
            }
            else {
                bodyNodes.Add(handlerBody);
            }

            // Commit-time guarantees: a subscription write is judged by the stage it lands in,
            // just like an action post-state, so stage requirements and policies cannot be bypassed.
            bodyNodes.AddRange(StagePolicyGuards(
                action: null, entity, policyStageName: null, stageEnumTypeName,
                subject: new ThisReference(),
                messageSuffix: stage => $" It would leave stage '{stage.Name}' invalid.",
                resultType: domainResultType,
                failureReturn: spec => FailureLowering.Return(domainResultType, spec),
                domain, metadata, actionNameOverride: methodName));
            bodyNodes.AddRange(dispatch.Success);
            bodyLocals.AddRange(dispatch.Locals);

            handlerBody = WithSuccessTail(new Block(bodyNodes, bodyLocals));
            methods.Add(new MethodDefinitionNode(
                methodName,
                domainResultType,
                Parameters: parameters.Count > 0 ? parameters : null,
                Body: handlerBody,
                AccessModifier: AccessModifier.Internal));
            if (provenance is not null) {
                var path = LoweringSourceLocations.Path(domain, entity);
                var location = LoweringSourceLocations.Own(entity);
                provenance.AddMethod(entity.Name, methodName, path, location);
                provenance.AnchorSubtree(handlerBody, path, location);
            }
        }
    }
}
