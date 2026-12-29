using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Interpretation;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Lowering;

// Contract events in a generated workspace domain project: each exported event gets a typed
// handler interface and a handler parameter threaded into the producing action, which dispatches
// the payload through that parameter inside its action before the caller saves.
public sealed partial class DomainModuleLowering {
    private sealed record ContractEventHook(
        ContractEventDeclaration Declaration,
        ValueType? Payload,
        ContractEventObservableKind Kind,
        string HandlerInterface,
        string HandlerProperty);

    private static string EventHandlerParameterName(string handlerProperty, IReadOnlySet<string> reserved) =>
        CrossDomainPorts.UniqueParameterName(
            DomainTypeMapping.ToCamelCase(handlerProperty), reserved, "Handler");

    internal enum ContractEventPayloadSourceKind {
        Parameter,
        ParameterProperty,
        EntityProperty,
    }

    internal readonly record struct ContractEventPayloadSource(
        ContractEventPayloadSourceKind Kind,
        string Name,
        string? PropertyName = null);

    /// <summary>
    /// The one payload-field source rule shared by analysis and lowering: a matching action
    /// parameter, a property of a value-type action parameter, or a property of the subject
    /// entity. Comparisons use DSL type names, never mapped C# names.
    /// </summary>
    internal static bool TryResolveEventPayloadSource(
        Domain domain,
        Entity entity,
        Action action,
        Property property,
        out ContractEventPayloadSource source,
        INodeMetadataProvider? analysis = null) {
        foreach (var parameter in action.Parameters) {
            if (string.Equals(parameter.Name, property.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(parameter.Type.TypeName, property.Type.TypeName, StringComparison.Ordinal)) {
                source = new ContractEventPayloadSource(ContractEventPayloadSourceKind.Parameter, parameter.Name);
                return true;
            }
            var valueType = FindEventValueType(domain, parameter.Type.TypeName);
            var valueProperty = valueType?.Properties.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, property.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.Type.TypeName, property.Type.TypeName, StringComparison.Ordinal));
            if (valueProperty is not null) {
                source = new ContractEventPayloadSource(
                    ContractEventPayloadSourceKind.ParameterProperty, parameter.Name, valueProperty.Name);
                return true;
            }
        }
        var entityProperty = DirectRelationshipFacts.GetProperties(domain, entity, analysis).FirstOrDefault(candidate =>
            string.Equals(candidate.Name, property.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.Type.TypeName, property.Type.TypeName, StringComparison.Ordinal));
        if (entityProperty is not null) {
            source = new ContractEventPayloadSource(ContractEventPayloadSourceKind.EntityProperty, entityProperty.Name);
            return true;
        }
        source = default;
        return false;
    }

    private static ValueType? FindEventValueType(Domain domain, string typeName) {
        var local = domain.Types.OfType<ValueType>().FirstOrDefault(type =>
            string.Equals(type.Name, typeName, StringComparison.Ordinal));
        if (local is not null)
            return local;
        return domain.ImportedContracts
            .SelectMany(contract => contract.Types)
            .FirstOrDefault(type => string.Equals(type.Name, typeName, StringComparison.Ordinal));
    }


    internal static TypeDefinitionNode BuildContractEventHandlerInterface(
        Domain domain, INodeMetadataProvider metadata, ContractEventDeclaration declaration) {
        var payload = domain.Types.OfType<ValueType>().FirstOrDefault(type =>
            string.Equals(type.Name, declaration.PayloadTypeName, StringComparison.Ordinal));
        var parameters = new List<Parameter> {
            new("aggregateId", TypeReference.To(typeof(string))),
            new("version", TypeReference.To(typeof(long))),
        };
        if (payload is not null) {
            // Payload members follow the shared contract value shape: PascalCase contract names become
            // camelCase hook parameters, and an enum member is nullable to match the contract record.
            var members = ContractValueShape.Members(payload, name => TryResolveEnumType(domain, metadata, name, out _));
            foreach (var member in members) {
                var property = payload.Properties.First(candidate =>
                    string.Equals(candidate.Name, member.DomainName, StringComparison.Ordinal));
                var typeRef = MapDomainTypeRef(property.Type, domain, metadata);
                if (member.IsEnum)
                    typeRef = new OptionalTypeReference(typeRef);
                parameters.Add(new Parameter(EventParameterName(property.Name), typeRef));
            }
        }
        return new TypeDefinitionNode(
            $"I{declaration.Name}Handler",
            Form: TypeDeclarationForm.Interface,
            Methods: [
                new MethodDefinitionNode(
                    "Handle",
                    new NamedTypeReference("DomainResult"),
                    Parameters: parameters),
            ]);
    }

    private static List<ContractEventHook> ContractEventHooks(Domain domain, Entity entity) {
        if (!DomainAccess.WorkspaceDomainApi(domain))
            return [];
        var hooks = new List<ContractEventHook>();
        foreach (var declaration in domain.ContractEvents) {
            if (!string.Equals(declaration.EntityName, entity.Name, StringComparison.Ordinal))
                continue;
            var resolved = ContractEventDeclaration.Resolve(domain, declaration);
            if (resolved is not { } target)
                continue;
            var payload = domain.Types.OfType<ValueType>().FirstOrDefault(type =>
                string.Equals(type.Name, declaration.PayloadTypeName, StringComparison.Ordinal));
            hooks.Add(new ContractEventHook(
                declaration,
                payload,
                target.Kind,
                $"I{declaration.Name}Handler",
                $"{declaration.Name}Handler"));
        }
        return hooks;
    }

    internal const string ContractEventVersionFieldName = "_eventVersion";

    private static IReadOnlyList<ContractEventHook> HooksForAction(
        IReadOnlyList<ContractEventHook> hooks, Action action) =>
        HooksForAction(hooks, action.Name, [action]);

    private static IReadOnlyList<ContractEventHook> HooksForAction(
        IReadOnlyList<ContractEventHook> hooks, string actionName, IReadOnlyList<Action> variants) =>
        [.. hooks.Where(hook =>
            (hook.Kind == ContractEventObservableKind.Action
                && string.Equals(hook.Declaration.ObservableName, actionName, StringComparison.Ordinal))
            || (hook.Kind == ContractEventObservableKind.Stage
                && variants.Any(variant => ActionReachesStage(variant, hook.Declaration.ObservableName))))];

    /// <summary>
    /// True when lowering emits at least one contract-event hook dispatch for this action on this
    /// entity: the same static <c>HooksForAction</c> rule that decides whether the generated
    /// wrapper bumps the aggregate event version.
    /// </summary>
    public static bool ActionDispatchesContractEventHook(Domain domain, Entity entity, string actionName) {
        if (ActionDispatchesSubscriptionHook(domain, entity, actionName))
            return true;
        var hooks = ContractEventHooks(domain, entity);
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
        return variants.Count > 0 && HooksForAction(hooks, actionName, variants).Count > 0;
    }

    /// <summary>
    /// True when an action's own effects can transition its entity into <paramref name="stageName"/>.
    /// A stage event is only dispatched from actions that can actually enter the stage.
    /// </summary>
    internal static bool ActionReachesStage(Action action, string stageName) =>
        EffectsReachStage(action.Effects, stageName);

    private static bool EffectsReachStage(IReadOnlyList<Poly.DomainModeling.Ontology.Effect> effects, string stageName) {
        foreach (var effect in effects) {
            switch (effect) {
                case Poly.DomainModeling.Ontology.Effects.StageTransitionEffect transition
                    when string.Equals(transition.TargetStage.StageName, stageName, StringComparison.Ordinal):
                    return true;
                case Poly.DomainModeling.Ontology.Effects.CompositeEffect composite
                    when EffectsReachStage(composite.Effects, stageName):
                    return true;
                case Poly.DomainModeling.Ontology.Effects.ConditionalEffect conditional
                    when EffectsReachStage(conditional.ThenEffects, stageName)
                        || EffectsReachStage(conditional.ElseEffects ?? [], stageName):
                    return true;
                case Poly.DomainModeling.Ontology.Effects.ForEachEffect loop
                    when EffectsReachStage(loop.Body, stageName):
                    return true;
            }
        }
        return false;
    }

    internal static string UnwiredContractEventHandlerMethodName(string actionName) =>
        $"__UnwiredContractEventHandler_{actionName}";

    private static (List<Node> Prologue, List<Node> Success, List<Node> Locals) BuildContractEventDispatch(
        Domain domain,
        Entity entity,
        Action action,
        IReadOnlyList<ContractEventHook> hooks,
        IReadOnlyList<Parameter> parameters,
        Node subject,
        Node returnType,
        string? stageEnumTypeName,
        string callerPath,
        INodeMetadataProvider analysis,
        List<MethodDefinitionNode> methods,
        bool trackVersion = false,
        IReadOnlyList<SubscriptionHook>? subscriptionHooks = null) {
        var prologue = new List<Node>();
        var success = new List<Node>();
        var locals = new List<Node>();
        var subHooks = subscriptionHooks ?? [];
        if (hooks.Count == 0 && subHooks.Count == 0)
            return (prologue, success, locals);
        var versionFieldName = ContractEventVersionNames.FieldName(entity);
        // The lowered module's host (the workspace simulator) observes contract events itself, so an
        // unwired handler is a success placeholder here; the C# printer replaces this private body with
        // DomainFailure.MissingHandler (#1599), the same seam operation ports use (#1576).
        var unwiredHandlerMethod = UnwiredContractEventHandlerMethodName(action.Name);
        if (!methods.Any(m => string.Equals(m.Name, unwiredHandlerMethod, StringComparison.Ordinal))) {
            Node successValue = returnType is NamedTypeReference { TypeArguments: { Count: 1 } typeArguments }
                ? new Invoke(new Member(returnType, "Success"), new NullForgiving(new Default(typeArguments[0])))
                : new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"));
            methods.Add(new MethodDefinitionNode(
                unwiredHandlerMethod,
                returnType,
                Body: new Block([new Return(successValue)]),
                AccessModifier: AccessModifier.Private));
        }
        var stageHooks = hooks.Where(hook => hook.Kind == ContractEventObservableKind.Stage).ToList();
        var hasStageSubHook = subHooks.Any(hook => hook.ObservableKind == SubscriptionObservableKind.Stage);
        Variable? stageBefore = null;
        if ((stageHooks.Count > 0 || hasStageSubHook) && stageEnumTypeName is not null) {
            stageBefore = new Variable("__stageBefore");
            locals.Add(stageBefore);
            prologue.Add(new Assignment(stageBefore, new Member(new ThisReference(), "CurrentStage")));
        }

        var plans = new List<(Node? Condition, List<Node> Guards, List<Node> Dispatch)>();
        for (var index = 0; index < hooks.Count; index++) {
            var hook = hooks[index];
            Node? condition = null;
            if (hook.Kind == ContractEventObservableKind.Stage) {
                if (stageEnumTypeName is null)
                    continue;
                var current = new Equal(
                    new Member(subject, "CurrentStage"),
                    new Member(new NamedTypeReference(stageEnumTypeName), hook.Declaration.ObservableName));
                condition = new Poly.AbstractSyntax.Nodes.And(
                    current,
                    new NotEqual(
                        stageBefore!,
                        new Member(new NamedTypeReference(stageEnumTypeName), hook.Declaration.ObservableName)));
            }

            var guards = BuildContractEventPayloadGuards(
                domain, entity, action, hook, parameters, subject, analysis, returnType);
            var eventResult = new Variable($"__eventResult{index}");
            var arguments = new List<Node> {
                BuildAggregateIdNode(domain, entity, analysis, subject),
                new Member(new ThisReference(), versionFieldName),
            };
            arguments.AddRange(BuildEventArgumentExpressions(domain, entity, action, hook, parameters, subject, analysis));
            var handlerName = HandlerParameterName(hook, action);
            var handlerMember = new Parameter(
                handlerName, new OptionalTypeReference(new NamedTypeReference(hook.HandlerInterface)));
            var guarded = new List<Node> {
                new Assignment(eventResult, new Invoke(new Member(handlerMember, "Handle"), [.. arguments])),
                new IfStatement(
                    new Poly.AbstractSyntax.Nodes.Not(new Member(eventResult, "IsSuccess")),
                    new Block([FailureLowering.Propagate(returnType, eventResult, callerPath)])),
            };
            var unwiredResult = new Variable($"__unwired{index}") { DeclaredType = returnType };
            var dispatch = new List<Node> {
                new IfStatement(
                    new NotEqual(handlerMember, new Constant(null)),
                    new Block(guarded, [eventResult]),
                    new Block([
                        new Assignment(unwiredResult, new Invoke(new Member(new ThisReference(), unwiredHandlerMethod))),
                        new IfStatement(
                            new Poly.AbstractSyntax.Nodes.Not(new Member(unwiredResult, "IsSuccess")),
                            new Block([new Return(unwiredResult)])),
                    ], [unwiredResult])),
            };
            plans.Add((condition, guards, dispatch));
        }
        // Validate every firing hook's full public payload before bumping the version or invoking
        // any hook. A stage hook only fires when its stage transition condition holds.
        foreach (var plan in plans) {
            if (plan.Guards.Count == 0)
                continue;
            if (plan.Condition is null)
                success.AddRange(plan.Guards);
            else
                success.Add(new IfStatement(plan.Condition, new Block(plan.Guards)));
        }
        if (trackVersion) {
            var version = new Member(new ThisReference(), versionFieldName);
            success.Add(new Assignment(version,
                new Poly.AbstractSyntax.Nodes.Add(version, new Constant(1L))));
        }
        foreach (var plan in plans) {
            success.AddRange(plan.Condition is null
                ? plan.Dispatch
                : [new IfStatement(plan.Condition, new Block(plan.Dispatch))]);
        }
        if (subHooks.Count > 0) {
            var aggregateIdVar = new Variable("__subAggregateId") { DeclaredType = TypeReference.To(typeof(string)) };
            locals.Add(aggregateIdVar);
            success.Add(new Assignment(aggregateIdVar, BuildAggregateIdNode(domain, entity, analysis, subject)));
            if (IsRequiredAggregateKey(domain, entity, analysis)) {
                var empty = new Poly.AbstractSyntax.Nodes.Or(
                    new Equal(aggregateIdVar, new Constant(null)),
                    new Equal(new Member(aggregateIdVar, "Length"), new Constant(0)));
                success.Add(new IfStatement(empty, new Block([
                    FailureLowering.Return(returnType, new FailureLowering.Spec(
                        FailureKind.Required,
                        new Constant($"Aggregate key is required for {entity.Name}.{action.Name}."),
                        callerPath)),
                ])));
            }
            var subIndex = 0;
            foreach (var group in subHooks.GroupBy(hook => (hook.ObservableKind, hook.ObservableName))) {
                Node? condition = null;
                if (group.Key.ObservableKind == SubscriptionObservableKind.Stage) {
                    if (stageEnumTypeName is null) {
                        subIndex += group.Count();
                        continue;
                    }
                    var current = new Equal(
                        new Member(subject, "CurrentStage"),
                        new Member(new NamedTypeReference(stageEnumTypeName), group.Key.ObservableName));
                    condition = new Poly.AbstractSyntax.Nodes.And(
                        current,
                        new NotEqual(
                            stageBefore!,
                            new Member(new NamedTypeReference(stageEnumTypeName), group.Key.ObservableName)));
                }
                var groupNodes = new List<Node>();
                var version = new Member(new ThisReference(), versionFieldName);
                groupNodes.Add(new Assignment(version,
                    new Poly.AbstractSyntax.Nodes.Add(version, new Constant(1L))));
                foreach (var hook in group) {
                    var index = subIndex++;
                    var handlerName = SubscriptionHookFacts.HandlerParameterName(hook);
                    var handlerMember = new Parameter(
                        handlerName,
                        new OptionalTypeReference(new NamedTypeReference(SubscriptionHookFacts.InterfaceName(hook))));
                    var arguments = new List<Node> {
                        aggregateIdVar,
                        new Member(new ThisReference(), versionFieldName),
                    };
                    foreach (var field in hook.CarriedFields) {
                        if (!DirectRelationshipFacts.TryGetProperty(domain, entity, field.Name, analysis, out var property))
                            throw new InvalidOperationException(
                                $"Subscription hook '{hook.SubscriptionId}' carried field '{field.Name}' is not a property of entity '{entity.Name}'.");
                        arguments.Add(new Member(subject, property.Name));
                    }
                    var resultVar = new Variable($"__subResult{index}");
                    var guarded = new List<Node> {
                        new Assignment(resultVar, new Invoke(
                            new Member(handlerMember, SubscriptionHookFacts.HandlerMethodName),
                            [.. arguments])),
                        new IfStatement(
                            new Poly.AbstractSyntax.Nodes.Not(new Member(resultVar, "IsSuccess")),
                            new Block([FailureLowering.Propagate(returnType, resultVar, callerPath)])),
                    };
                    var unwiredResult = new Variable($"__unwiredSub{index}") { DeclaredType = returnType };
                    groupNodes.Add(new IfStatement(
                        new NotEqual(handlerMember, new Constant(null)),
                        new Block(guarded, [resultVar]),
                        new Block([
                            new Assignment(unwiredResult, new Invoke(new Member(new ThisReference(), unwiredHandlerMethod))),
                            new IfStatement(
                                new Poly.AbstractSyntax.Nodes.Not(new Member(unwiredResult, "IsSuccess")),
                                new Block([new Return(unwiredResult)])),
                        ], [unwiredResult])));
                }
                success.AddRange(condition is null
                    ? groupNodes
                    : [new IfStatement(condition, new Block(groupNodes))]);
            }
        }
        return (prologue, success, locals);
    }

    private static IReadOnlyList<string> AggregateKeyNames(
        Domain domain, Entity entity, INodeMetadataProvider analysis) =>
        entity.KeyProperties.Count > 0
            ? entity.KeyProperties
            : DirectRelationshipFacts.TryGetProperty(domain, entity, "Id", analysis, out _)
                ? ["Id"]
                : [];

    private static bool IsRequiredAggregateKey(Domain domain, Entity entity, INodeMetadataProvider analysis) {
        var keyNames = AggregateKeyNames(domain, entity, analysis);
        if (keyNames.Count == 0)
            return true;
        foreach (var name in keyNames) {
            if (!DirectRelationshipFacts.TryGetProperty(domain, entity, name, analysis, out var property)
                || property.Constraints.OfType<Poly.DomainModeling.Ontology.Constraints.OptionalConstraint>().Any())
                return false;
        }
        return true;
    }

    private static List<Node> BuildContractEventPayloadGuards(
        Domain domain,
        Entity entity,
        Action action,
        ContractEventHook hook,
        IReadOnlyList<Parameter> parameters,
        Node subject,
        INodeMetadataProvider analysis,
        Node returnType) {
        var guards = new List<Node>();
        if (hook.Payload is not { } payload)
            return guards;
        var sources = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var property in payload.Properties)
            sources[property.Name] = EventPayloadSourceNode(domain, entity, action, hook, payload, property, parameters, subject, analysis);
        guards.AddRange(ValuePayloadGuardWriter.GuardsForResolvedPayload(
            payload, domain, analysis, returnType, property => sources[property.Name], payload.Name));
        return guards;
    }

    /// <summary>
    /// The producing aggregate's identity as one string: declared key properties in order
    /// (comma-separated, culture-invariant), falling back to an <c>Id</c> property, then empty.
    /// The simulator's <c>ProducerKey</c> uses the same rule so generated and simulated keys agree.
    /// </summary>
    private static Node BuildAggregateIdNode(
        Domain domain, Entity entity, INodeMetadataProvider analysis, Node subject) {
        var keyNames = AggregateKeyNames(domain, entity, analysis);
        if (keyNames.Count == 0)
            throw new InvalidOperationException(
                $"Entity '{entity.Name}' declares a contract event but has no key(...) designation or Id property to identify its aggregate.");
        Node? result = null;
        foreach (var name in keyNames) {
            var value = KeyValueString(domain, entity, analysis, name, subject);
            result = result is null
                ? value
                : new Poly.AbstractSyntax.Nodes.Add(
                    new Poly.AbstractSyntax.Nodes.Add(result, new Constant(",")), value);
        }
        return result!;
    }

    private static Node KeyValueString(
        Domain domain, Entity entity, INodeMetadataProvider analysis, string name, Node subject) {
        var member = new Member(subject, name);
        var property = DirectRelationshipFacts.TryGetProperty(domain, entity, name, analysis, out var found)
            ? found
            : null;
        if (property is not null && property.Type.TypeName is "Text" or "String") {
            return property.Constraints.OfType<Poly.DomainModeling.Ontology.Constraints.OptionalConstraint>().Any()
                ? new Poly.AbstractSyntax.Nodes.Coalesce(member, new Constant(""))
                : member;
        }
        var text = new Invoke(
            new Member(new NamedTypeReference("Convert", "System"), "ToString"),
            new TypeCast(member, new OptionalTypeReference(new NamedTypeReference("object"))),
            new Member(new NamedTypeReference("CultureInfo", "System.Globalization"), "InvariantCulture"));
        return new Poly.AbstractSyntax.Nodes.Coalesce(text, new Constant(""));
    }

    private static List<Node> BuildEventArgumentExpressions(
        Domain domain,
        Entity entity,
        Action action,
        ContractEventHook hook,
        IReadOnlyList<Parameter> parameters,
        Node subject,
        INodeMetadataProvider analysis) {
        var arguments = new List<Node>();
        if (hook.Payload is not { } payload)
            return arguments;
        foreach (var property in payload.Properties)
            arguments.Add(NormalizeEventPayloadValue(
                domain, property,
                EventPayloadSourceNode(domain, entity, action, hook, payload, property, parameters, subject, analysis)));
        return arguments;
    }

    /// <summary>
    /// #1657: an event payload field that is a DateTime or a value/contract record carrying one
    /// crosses the module boundary as its UTC instant, through the shared shape walker.
    /// </summary>
    private static Node NormalizeEventPayloadValue(Domain domain, Property property, Node value) {
        if (DateTimeNormalization.IsDateTimeType(property.Type.TypeName))
            return DateTimeNormalization.ToUtc(value);
        return DateTimeNormalization.NormalizeValue(domain, property.Type.TypeName, value) ?? value;
    }

    private static Node EventPayloadSourceNode(
        Domain domain,
        Entity entity,
        Action action,
        ContractEventHook hook,
        ValueType payload,
        Property property,
        IReadOnlyList<Parameter> parameters,
        Node subject,
        INodeMetadataProvider analysis) {
        if (!TryResolveEventPayloadSource(domain, entity, action, property, out var source, analysis)) {
            throw new InvalidOperationException(
                $"Contract event '{hook.Declaration.Name}' on {entity.Name}.{action.Name} cannot source payload field " +
                $"'{property.Name}' of '{payload.Name}'. Add a matching action parameter or entity property.");
        }
        return source.Kind switch {
            ContractEventPayloadSourceKind.Parameter => ResolveParameter(source.Name, parameters, out var directParameter)
                ? new Parameter(directParameter.Name, directParameter.TypeReference)
                : throw new InvalidOperationException($"Contract event payload parameter '{source.Name}' was not mapped."),
            ContractEventPayloadSourceKind.ParameterProperty => ResolveParameter(source.Name, parameters, out var ownerParameter)
                ? new Member(new Parameter(ownerParameter.Name, ownerParameter.TypeReference), source.PropertyName!)
                : throw new InvalidOperationException($"Contract event payload parameter '{source.Name}' was not mapped."),
            ContractEventPayloadSourceKind.EntityProperty => new Member(subject, source.Name),
            _ => throw new InvalidOperationException("Unknown contract event payload source kind."),
        };
    }

    private static bool ResolveParameter(
        string name, IReadOnlyList<Parameter> parameters, out Parameter parameter) {
        foreach (var candidate in parameters) {
            if (string.Equals(candidate.Name, name, StringComparison.Ordinal)) {
                parameter = candidate;
                return true;
            }
        }
        parameter = null!;
        return false;
    }

    private static string HandlerParameterName(ContractEventHook hook, Action action) {
        var reserved = new HashSet<string>(
            action.Parameters.Select(parameter => parameter.Name), StringComparer.Ordinal) { "db" };
        return EventHandlerParameterName(hook.HandlerProperty, reserved);
    }

    private static string? PortInterfaceName(Node? typeReference) => typeReference switch {
        NamedTypeReference named => named.TypeName,
        _ => null,
    };

    private static void CollectCrossDomainPortInvocations(
        Node node, IReadOnlySet<string> interfaceNames, Dictionary<string, string> ports) {
        if (node is Invoke { Delegate: Member { Value: Parameter port } }
            && PortInterfaceName(port.TypeReference) is { } interfaceName
            && interfaceNames.Contains(interfaceName)) {
            ports.TryAdd(port.Name, interfaceName);
        }
        foreach (var child in node.Children) {
            if (child is not null)
                CollectCrossDomainPortInvocations(child, interfaceNames, ports);
        }
    }

    /// <summary>
    /// Contributed parameters for workspace cross-domain seams: each direct cross-domain access
    /// port and each contract-event handler is a method parameter threaded through its callers,
    /// never mutable entity state. A cross-domain port parameter is non-optional so generated code
    /// cannot call through null; an unwired handler is refused by the generated action body.
    /// </summary>
    internal static IReadOnlyList<MethodContribution> WorkspaceContractContributions(
        IReadOnlyList<TypeDefinitionNode> module, Domain domain, AnalysisResult analysis) {
        ArgumentNullException.ThrowIfNull(analysis);
        var contributions = new List<MethodContribution>(DeclaredKeyContributions(module, domain));
        AddSubscriptionHookContributions(module, domain, contributions);
        if (!DomainAccess.WorkspaceDomainApi(domain))
            return contributions;
        var interfaceNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var contract in domain.ImportedContracts)
            foreach (var surface in contract.EntitySurfaces)
                interfaceNames.Add(CrossDomainPorts.InterfaceName(contract, surface));
        foreach (var entity in domain.Types.OfType<Entity>().OrderBy(candidate => candidate.Name, StringComparer.Ordinal)) {
            var type = module.FirstOrDefault(candidate => string.Equals(candidate.Name, entity.Name, StringComparison.Ordinal));
            if (type is null)
                continue;
            foreach (var method in type.Methods ?? []) {
                if (method.Body is null)
                    continue;
                var ports = new Dictionary<string, string>(StringComparer.Ordinal);
                CollectCrossDomainPortInvocations(method.Body, interfaceNames, ports);
                if (ports.Count == 0)
                    continue;
                contributions.Add(new MethodContribution(
                    "workspace.crossdomain." + entity.Name,
                    entity.Name,
                    method.Name,
                    ContributionPlacement.Start,
                    [.. ports.Select(pair => new ContributedParameter(
                        pair.Key,
                        new NamedTypeReference(pair.Value),
                        ThreadToCallers: true))],
                    Provenance: $"{entity.Name}.{method.Name} cross-domain access port"));
            }

            var hooks = ContractEventHooks(domain, entity);
            if (hooks.Count == 0)
                continue;
            var variants = new List<Action>();
            variants.AddRange(entity.Actions);
            foreach (var stage in entity.Stages)
                variants.AddRange(stage.Actions);
            foreach (var group in variants.GroupBy(action => action.Name, StringComparer.Ordinal)) {
                var method = type.Methods?.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, group.Key, StringComparison.Ordinal));
                if (method is null)
                    continue;
                var representative = group.First();
                var actionHooks = HooksForAction(hooks, group.Key, [.. group]);
                if (actionHooks.Count == 0)
                    continue;
                var reserved = group.SelectMany(action => action.Parameters)
                    .Select(parameter => parameter.Name)
                    .ToHashSet(StringComparer.Ordinal);
                reserved.Add("db");
                var parameters = new List<ContributedParameter>();
                foreach (var hook in actionHooks) {
                    var parameterName = EventHandlerParameterName(hook.HandlerProperty, reserved);
                    reserved.Add(parameterName);
                    parameters.Add(new ContributedParameter(
                        parameterName,
                        new OptionalTypeReference(new NamedTypeReference(hook.HandlerInterface)),
                        ThreadToCallers: true));
                }
                contributions.Add(new MethodContribution(
                    "workspace.handler." + entity.Name,
                    entity.Name,
                    method.Name,
                    ContributionPlacement.Start,
                    parameters,
                    Provenance: $"{entity.Name}.{group.Key} contract event handler"));
                var internalVariantName = InternalEventFacts.EntityActionMethodName(group.Key);
                if (InternalEventFacts.SubscriberPlanForAction(domain, entity, group.Key, [.. group]) is { IsStateless: false }
                    && type.Methods?.Any(candidate => string.Equals(candidate.Name, internalVariantName, StringComparison.Ordinal)) == true) {
                    contributions.Add(new MethodContribution(
                        "workspace.handler." + entity.Name,
                        entity.Name,
                        internalVariantName,
                        ContributionPlacement.Start,
                        parameters,
                        Provenance: $"{entity.Name}.{group.Key} internal event action contract event handler"));
                }
            }
        }
        return contributions;
    }

    private static void AddSubscriptionHookContributions(
        IReadOnlyList<TypeDefinitionNode> module,
        Domain domain,
        List<MethodContribution> contributions) {
        foreach (var entity in domain.Types.OfType<Entity>().OrderBy(candidate => candidate.Name, StringComparer.Ordinal)) {
            var hooks = SubscriptionHooksForEntity(domain, entity);
            if (hooks.Count == 0)
                continue;
            var type = module.FirstOrDefault(candidate => string.Equals(candidate.Name, entity.Name, StringComparison.Ordinal));
            if (type is null)
                continue;
            var variants = new List<Action>();
            variants.AddRange(entity.Actions);
            foreach (var stage in entity.Stages)
                variants.AddRange(stage.Actions);
            foreach (var group in variants.GroupBy(action => action.Name, StringComparer.Ordinal)) {
                var method = type.Methods?.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, group.Key, StringComparison.Ordinal));
                if (method is null)
                    continue;
                var actionHooks = SubscriptionHooksForAction(hooks, group.Key, [.. group]);
                if (actionHooks.Count == 0)
                    continue;
                contributions.Add(new MethodContribution(
                    "workspace.subscription." + entity.Name,
                    entity.Name,
                    method.Name,
                    ContributionPlacement.Start,
                    [.. actionHooks.Select(hook => new ContributedParameter(
                        SubscriptionHookFacts.HandlerParameterName(hook),
                        new OptionalTypeReference(new NamedTypeReference(SubscriptionHookFacts.InterfaceName(hook))),
                        ThreadToCallers: true))],
                    Provenance: $"{entity.Name}.{group.Key} subscription hook handler"));
                var internalVariantName = InternalEventFacts.EntityActionMethodName(group.Key);
                if (type.Methods?.Any(candidate => string.Equals(candidate.Name, internalVariantName, StringComparison.Ordinal)) == true
                    && actionHooks.Count > 0) {
                    contributions.Add(new MethodContribution(
                        "workspace.subscription." + entity.Name,
                        entity.Name,
                        internalVariantName,
                        ContributionPlacement.Start,
                        [.. actionHooks.Select(hook => new ContributedParameter(
                            SubscriptionHookFacts.HandlerParameterName(hook),
                            new OptionalTypeReference(new NamedTypeReference(SubscriptionHookFacts.InterfaceName(hook))),
                            ThreadToCallers: true))],
                        Provenance: $"{entity.Name}.{group.Key} internal event action subscription hook handler"));
                }
            }
        }
    }
}
