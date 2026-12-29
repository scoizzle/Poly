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

// Subscriber-only subscription hooks: producer-side hook dispatch and workspace parameter
// contributions. A producer action increments its subscription version and calls each hook
// subscribed to its observable through a threaded interface parameter.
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

    private static (List<Node> Prologue, List<Node> Success, List<Node> Locals) BuildSubscriptionDispatch(
        Domain domain,
        Entity entity,
        Action action,
        IReadOnlyList<SubscriptionHook> subscriptionHooks,
        Node subject,
        Node returnType,
        string? stageEnumTypeName,
        string callerPath,
        INodeMetadataProvider analysis,
        List<MethodDefinitionNode> methods) {
        var prologue = new List<Node>();
        var success = new List<Node>();
        var locals = new List<Node>();
        if (subscriptionHooks.Count == 0)
            return (prologue, success, locals);
        var versionFieldName = SubscriptionVersionNames.FieldName(entity);
        // The lowered module's host (the workspace simulator) observes subscriptions itself, so an
        // unwired handler is a success placeholder here; the C# printer replaces this private body with
        // DomainFailure.MissingHandler, the same seam operation ports use.
        var unwiredHandlerMethod = UnwiredSubscriptionHandlerMethodName(action.Name);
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
        var hasStageSubHook = subscriptionHooks.Any(hook => hook.ObservableKind == SubscriptionObservableKind.Stage);
        Variable? stageBefore = null;
        if (hasStageSubHook && stageEnumTypeName is not null) {
            stageBefore = new Variable("__stageBefore");
            locals.Add(stageBefore);
            prologue.Add(new Assignment(stageBefore, new Member(new ThisReference(), "CurrentStage")));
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
                    new Constant($"Aggregate key is required for {entity.Name}.{action.Name}."),
                    callerPath)),
            ])));
        }
        var subIndex = 0;
        var hasStage = false;
        foreach (var group in subscriptionHooks.GroupBy(hook => (hook.ObservableKind, hook.ObservableName))) {
            Node? condition = null;
            if (group.Key.ObservableKind == SubscriptionObservableKind.Stage) {
                hasStage = true;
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
        if (hasStage && stageBefore is null)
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

    internal static void CollectSubscriptionHookContributionsForTests(
        IReadOnlyList<TypeDefinitionNode> module, Domain domain, List<MethodContribution> contributions) =>
        AddSubscriptionHookContributions(module, domain, contributions);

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
