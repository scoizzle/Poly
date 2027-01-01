using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Interpretation;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Lowering;

// Subscriber-only subscription hooks: producer-side stage-entry hook dispatch and workspace
// parameter contributions. A producer action that transitions into a subscribed stage increments
// its subscription version and calls each matching hook through a threaded interface parameter;
// creating an instance into a subscribed initial stage dispatches create-time hooks.
public sealed partial class DomainModuleLowering {
    internal const string SubscriptionVersionFieldName = "_subscriptionVersion";

    /// <summary>
    /// True when an action's own effects can transition its entity into <paramref name="stageName"/>.
    /// A stage subscription is only dispatched from actions that can actually enter the stage.
    /// </summary>
    internal static bool ActionReachesStage(Action action, string stageName) =>
        EffectsReachStage(action.Effects, stageName);

    private static bool EffectsReachStage(IReadOnlyList<Effect> effects, string stageName) {
        foreach (var effect in effects) {
            switch (effect) {
                case StageTransitionEffect transition
                    when string.Equals(transition.TargetStage.StageName, stageName, StringComparison.Ordinal):
                    return true;
                case CompositeEffect composite when EffectsReachStage(composite.Effects, stageName):
                    return true;
                case ConditionalEffect conditional
                    when EffectsReachStage(conditional.ThenEffects, stageName)
                        || EffectsReachStage(conditional.ElseEffects ?? [], stageName):
                    return true;
                case ForEachEffect loop when EffectsReachStage(loop.Body, stageName):
                    return true;
            }
        }
        return false;
    }

    internal static string UnwiredSubscriptionHandlerMethodName(string actionName) =>
        $"__UnwiredSubscriptionHandler_{actionName}";

    private static (List<Node> Success, List<Node> Locals) BuildCreateSubscriptionDispatch(
        Domain domain,
        Entity entity,
        IReadOnlyList<SubscriptionHook> subscriptionHooks,
        Node subject,
        Node returnType,
        string? stageEnumTypeName,
        INodeMetadataProvider analysis,
        List<MethodDefinitionNode> methods) {
        var success = new List<Node>();
        var locals = new List<Node>();
        if (subscriptionHooks.Count == 0 || stageEnumTypeName is null)
            return (success, locals);
        var unwiredHandlerMethod = UnwiredSubscriptionHandlerMethodName("Create");
        if (!methods.Any(m => string.Equals(m.Name, unwiredHandlerMethod, StringComparison.Ordinal))) {
            Node successValue = returnType is NamedTypeReference { TypeArguments: { Count: 1 } typeArguments }
                ? new Invoke(new Member(returnType, "Success"), new NullForgiving(new Default(typeArguments[0])))
                : new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"));
            methods.Add(new MethodDefinitionNode(
                unwiredHandlerMethod,
                returnType,
                Body: new Block([new Return(successValue)]),
                IsStatic: true,
                AccessModifier: AccessModifier.Private));
        }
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
                    new Constant($"Aggregate key is required for {entity.Name}.Create."),
                    $"{entity.Name}.Create",
                    Code: FailureCodes.At(domain.Name, $"{entity.Name}.Create", FailureKind.Required))),
            ])));
        }
        var subIndex = 0;
        foreach (var group in subscriptionHooks.GroupBy(hook => hook.ObservableName)) {
            var condition = new Equal(
                new Member(subject, "CurrentStage"),
                new Member(new NamedTypeReference(stageEnumTypeName), group.Key));
            var groupNodes = new List<Node>();
            foreach (var hook in group) {
                var index = subIndex++;
                var handlerName = SubscriptionHookFacts.HandlerParameterName(hook);
                var handlerMember = new Parameter(
                    handlerName,
                    new OptionalTypeReference(new NamedTypeReference(SubscriptionHookFacts.InterfaceName(hook))));
                var arguments = new List<Node> {
                    aggregateIdVar,
                    new Constant(0L),
                };
                foreach (var field in hook.CarriedFields) {
                    if (!DirectRelationshipFacts.TryGetProperty(domain, entity, field.Name, analysis, out var property))
                        throw new InvalidOperationException(
                            $"Subscription hook '{hook.SubscriptionId}' carried field '{field.Name}' is not a property of entity '{entity.Name}'.");
                    arguments.Add(new Member(subject, property.Name));
                }
                if (hook.CarriesPrincipal)
                    arguments.Add(new Parameter(ActorRuntimeNames.PrincipalParameter));
                var resultVar = new Variable($"__subResult{index}");
                var guarded = new List<Node> {
                    new Assignment(resultVar, new Invoke(
                        new Member(handlerMember, SubscriptionHookFacts.HandlerMethodName),
                        [.. arguments])),
                    new IfStatement(
                        new Poly.AbstractSyntax.Nodes.Not(new Member(resultVar, "IsSuccess")),
                        new Block([FailureLowering.Propagate(returnType, resultVar, $"{entity.Name}.Create")])),
                };
                var unwiredResult = new Variable($"__unwiredSub{index}") { DeclaredType = returnType };
                groupNodes.Add(new IfStatement(
                    new NotEqual(handlerMember, new Constant(null)),
                    new Block(guarded, [resultVar]),
                    new Block([
                        new Assignment(unwiredResult, new Invoke(new Member(new NamedTypeReference(entity.Name), unwiredHandlerMethod))),
                        new IfStatement(
                            new Poly.AbstractSyntax.Nodes.Not(new Member(unwiredResult, "IsSuccess")),
                            new Block([new Return(unwiredResult)])),
                    ], [unwiredResult])));
            }
            success.Add(new IfStatement(condition, new Block(groupNodes)));
        }
        return (success, locals);
    }

    private static (List<Node> Prologue, List<Node> Success, List<Node> Locals) BuildSubscriptionDispatch(
        Domain domain,
        Entity entity,
        Action? action,
        IReadOnlyList<SubscriptionHook> subscriptionHooks,
        Node subject,
        Node returnType,
        string? stageEnumTypeName,
        string callerPath,
        INodeMetadataProvider analysis,
        List<MethodDefinitionNode> methods,
        string? dispatchName = null) {
        var prologue = new List<Node>();
        var success = new List<Node>();
        var locals = new List<Node>();
        if (subscriptionHooks.Count == 0)
            return (prologue, success, locals);
        var actionName = dispatchName ?? action?.Name ?? "Subscription";
        var versionFieldName = SubscriptionVersionNames.FieldName(entity);
        // The lowered module's host (the workspace simulator) observes subscriptions itself, so an
        // unwired handler is a success placeholder here; the C# printer replaces this private body with
        // DomainFailure.MissingHandler, the same seam operation ports use.
        var unwiredHandlerMethod = UnwiredSubscriptionHandlerMethodName(actionName);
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
        Variable? stageBefore = null;
        if (stageEnumTypeName is not null) {
            stageBefore = new Variable("__stageBefore");
            locals.Add(stageBefore);
            prologue.Add(new Assignment(stageBefore, new Member(new ThisReference(), "CurrentStage")));
        }

        var aggregateIdVar = new Variable("__subAggregateId") { DeclaredType = TypeReference.To(typeof(string)) };
        locals.Add(aggregateIdVar);
        success.Add(new Assignment(aggregateIdVar, BuildAggregateIdNode(domain, entity, analysis, subject)));
        Node? requiredKeyGuard = null;
        if (IsRequiredAggregateKey(domain, entity, analysis)) {
            var empty = new Poly.AbstractSyntax.Nodes.Or(
                new Equal(aggregateIdVar, new Constant(null)),
                new Equal(new Member(aggregateIdVar, "Length"), new Constant(0)));
            requiredKeyGuard = new IfStatement(empty, new Block([
                FailureLowering.Return(returnType, new FailureLowering.Spec(
                    FailureKind.Required,
                    new Constant($"Aggregate key is required for {entity.Name}.{actionName}."),
                    callerPath,
                    Code: FailureCodes.At(domain.Name, callerPath, FailureKind.Required))),
            ]));
        }
        var subIndex = 0;
        var versionMember = new Member(new ThisReference(), versionFieldName);
        var groups = new List<(Node? Condition, List<Node> Nodes)>();
        foreach (var group in subscriptionHooks.GroupBy(hook => hook.ObservableName)) {
            if (stageEnumTypeName is null) {
                subIndex += group.Count();
                continue;
            }
            var current = new Equal(
                new Member(subject, "CurrentStage"),
                new Member(new NamedTypeReference(stageEnumTypeName), group.Key));
            Node? condition = new Poly.AbstractSyntax.Nodes.And(
                current,
                new NotEqual(
                    stageBefore!,
                    new Member(new NamedTypeReference(stageEnumTypeName), group.Key)));
            var groupNodes = new List<Node>();
            foreach (var hook in group) {
                var index = subIndex++;
                var handlerName = SubscriptionHookFacts.HandlerParameterName(hook);
                var handlerMember = new Parameter(
                    handlerName,
                    new OptionalTypeReference(new NamedTypeReference(SubscriptionHookFacts.InterfaceName(hook))));
                var arguments = new List<Node> {
                    aggregateIdVar,
                    versionMember,
                };
                foreach (var field in hook.CarriedFields) {
                    if (!DirectRelationshipFacts.TryGetProperty(domain, entity, field.Name, analysis, out var property))
                        throw new InvalidOperationException(
                            $"Subscription hook '{hook.SubscriptionId}' carried field '{field.Name}' is not a property of entity '{entity.Name}'.");
                    arguments.Add(new Member(subject, property.Name));
                }
                if (hook.CarriesPrincipal)
                    arguments.Add(new Parameter(ActorRuntimeNames.PrincipalParameter));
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
            groups.Add((condition, groupNodes));
        }
        // One successful mutation that fires any subscription observable gets one new version;
        // every fact it fires shares that version, and no observable firing leaves it unchanged.
        var versionIncrement = new Assignment(
            versionMember,
            new Poly.AbstractSyntax.Nodes.Add(versionMember, new Constant(1L)));
        if (groups.Any(group => group.Condition is null)) {
            if (requiredKeyGuard is not null)
                success.Add(requiredKeyGuard);
            success.Add(versionIncrement);
            foreach (var (condition, groupNodes) in groups)
                success.AddRange(condition is null ? groupNodes : [new IfStatement(condition, new Block(groupNodes))]);
        }
        else if (groups.Count == 1) {
            var single = new List<Node>();
            if (requiredKeyGuard is not null)
                single.Add(requiredKeyGuard);
            single.Add(versionIncrement);
            single.AddRange(groups[0].Nodes);
            success.Add(new IfStatement(groups[0].Condition!, new Block(single)));
        }
        else if (groups.Count > 1) {
            Node combined = groups[0].Condition!;
            for (var index = 1; index < groups.Count; index++)
                combined = new Poly.AbstractSyntax.Nodes.Or(combined, groups[index].Condition!);
            var guardedGroups = new List<Node>();
            if (requiredKeyGuard is not null)
                guardedGroups.Add(requiredKeyGuard);
            guardedGroups.Add(versionIncrement);
            foreach (var (condition, groupNodes) in groups)
                guardedGroups.Add(new IfStatement(condition!, new Block(groupNodes)));
            success.Add(new IfStatement(combined, new Block(guardedGroups)));
        }
        else if (requiredKeyGuard is not null) {
            success.Add(requiredKeyGuard);
        }
        if (stageBefore is null)
            prologue.Clear();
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
                $"Entity '{entity.Name}' publishes a subscription observable but has no key(...) designation or Id property to identify its aggregate.");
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

    private static bool BodyReferencesParameter(Node? node, string parameterName) {
        if (node is null)
            return false;
        if (node is Parameter parameter
            && string.Equals(parameter.Name, parameterName, StringComparison.Ordinal))
            return true;
        foreach (var child in node.Children)
            if (child is not null && BodyReferencesParameter(child, parameterName))
                return true;
        return false;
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
            var createHooks = SubscriptionHooksForCreate(hooks, entity);
            if (createHooks.Count > 0) {
                foreach (var createMethodName in new[] { "Create", "CreateWithState" }) {
                    var createMethod = type.Methods?.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, createMethodName, StringComparison.Ordinal));
                    if (createMethod is null)
                        continue;
                    contributions.Add(new MethodContribution(
                        "workspace.subscription.create." + entity.Name,
                        entity.Name,
                        createMethod.Name,
                        ContributionPlacement.Start,
                        [.. createHooks.Select(hook => new ContributedParameter(
                            SubscriptionHookFacts.HandlerParameterName(hook),
                            new OptionalTypeReference(new NamedTypeReference(SubscriptionHookFacts.InterfaceName(hook))),
                            ThreadToCallers: true))],
                        Provenance: $"{entity.Name}.Create subscription hook handler"));
                }
            }
            var planEntries = RuntimeAnalysisCache.Analysis(domain)
                .GetMetadata<DomainSubscriptionPlanMetadata>(domain)?.Entries ?? [];
            var applyStems = planEntries.Count == 0
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : SubscriptionHookFacts.AllocateStems(entity, domain, planEntries);
            var applyMethodNames = planEntries
                .Select(entry => "Apply" + applyStems[entry.SubscriptionId])
                .ToHashSet(StringComparer.Ordinal);
            foreach (var applyMethod in type.Methods ?? []) {
                if (!applyMethodNames.Contains(applyMethod.Name))
                    continue;
                var applyHooks = hooks
                    .Where(hook => BodyReferencesParameter(applyMethod.Body, SubscriptionHookFacts.HandlerParameterName(hook)))
                    .ToList();
                if (applyHooks.Count == 0)
                    continue;
                contributions.Add(new MethodContribution(
                    "workspace.subscription.apply." + entity.Name,
                    entity.Name,
                    applyMethod.Name,
                    ContributionPlacement.Start,
                    [.. applyHooks.Select(hook => new ContributedParameter(
                        SubscriptionHookFacts.HandlerParameterName(hook),
                        new OptionalTypeReference(new NamedTypeReference(SubscriptionHookFacts.InterfaceName(hook))),
                        ThreadToCallers: true))],
                    Provenance: $"{entity.Name}.{applyMethod.Name} subscription hook handler"));
            }
            var variants = new List<Action>();
            variants.AddRange(entity.Actions);
            foreach (var stage in entity.Stages)
                variants.AddRange(stage.Actions);
            foreach (var group in variants.GroupBy(action => action.Name, StringComparer.Ordinal)) {
                var method = type.Methods?.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, group.Key, StringComparison.Ordinal));
                if (method is null)
                    continue;
                var actionHooks = SubscriptionHooksForAction(hooks, [.. group]);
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
            }
        }
    }

    /// <summary>
    /// Contributed parameters for workspace seams: each direct cross-domain access port and each
    /// subscription hook handler is a method parameter threaded through its callers, never mutable
    /// entity state. A cross-domain port parameter is non-optional so generated code cannot call
    /// through null; an unwired subscription handler is refused by the generated action body.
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
        }
        return contributions;
    }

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

    private static string? PortInterfaceName(Node? typeReference) => typeReference switch {
        NamedTypeReference named => named.TypeName,
        _ => null,
    };
}
