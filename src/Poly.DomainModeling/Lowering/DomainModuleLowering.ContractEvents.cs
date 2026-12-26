using Poly.DomainModeling.Analysis;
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
// handler interface and a hook property on the producing entity, and the producing action
// dispatches the payload through that hook inside its action scope before it commits.
public sealed partial class DomainModuleLowering {
    private sealed record ContractEventHook(
        ContractEventDeclaration Declaration,
        ValueType? Payload,
        ContractEventObservableKind Kind,
        string HandlerInterface,
        string HandlerProperty);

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
        out ContractEventPayloadSource source) {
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
        var entityProperty = entity.Properties.FirstOrDefault(candidate =>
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
        var parameters = payload is null
            ? []
            : payload.Properties
                .Select(property => new Parameter(EventParameterName(property.Name), MapDomainTypeRef(property.Type, domain, metadata)))
                .ToList();
        return new TypeDefinitionNode(
            $"I{declaration.Name}Handler",
            Form: TypeDeclarationForm.Interface,
            Methods: [
                new MethodDefinitionNode(
                    "Handle",
                    new NamedTypeReference("DomainResult"),
                    Parameters: parameters.Count == 0 ? null : parameters),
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
        List<MethodDefinitionNode> methods) {
        var prologue = new List<Node>();
        var success = new List<Node>();
        var locals = new List<Node>();
        if (hooks.Count == 0)
            return (prologue, success, locals);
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
        Variable? stageBefore = null;
        if (stageHooks.Count > 0 && stageEnumTypeName is not null) {
            stageBefore = new Variable("__stageBefore");
            locals.Add(stageBefore);
            prologue.Add(new Assignment(stageBefore, new Member(new ThisReference(), "CurrentStage")));
        }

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

            var handler = new Variable($"__handler{index}") {
                DeclaredType = new OptionalTypeReference(new NamedTypeReference(hook.HandlerInterface)),
            };
            var eventResult = new Variable($"__eventResult{index}");
            var arguments = BuildEventArgumentExpressions(domain, entity, action, hook, parameters, subject);
            var handlerMember = new Member(subject, hook.HandlerProperty);
            var dispatch = new List<Node> {
                new Assignment(handler, handlerMember),
            };
            var guarded = new List<Node> {
                new Assignment(eventResult, new Invoke(new Member(handler, "Handle"), [.. arguments])),
                new IfStatement(
                    new Poly.AbstractSyntax.Nodes.Not(new Member(eventResult, "IsSuccess")),
                    new Block([FailureLowering.Propagate(returnType, eventResult, callerPath)])),
            };
            var unwiredResult = new Variable($"__unwired{index}") { DeclaredType = returnType };
            dispatch.Add(new IfStatement(
                new NotEqual(handler, new Constant(null)),
                new Block(guarded, [eventResult]),
                new Block([
                    new Assignment(unwiredResult, new Invoke(new Member(new ThisReference(), unwiredHandlerMethod))),
                    new IfStatement(
                        new Poly.AbstractSyntax.Nodes.Not(new Member(unwiredResult, "IsSuccess")),
                        new Block([new Return(unwiredResult)])),
                ], [unwiredResult])));
            // Handler variable is declared in the enclosing wrapper/body locals so its default is
            // assigned before the condition; the result is scoped to the guarded block.
            locals.Add(handler);
            success.AddRange(condition is null
                ? dispatch
                : [new IfStatement(condition, new Block(dispatch))]);
        }
        return (prologue, success, locals);
    }

    private static List<Node> BuildEventArgumentExpressions(
        Domain domain,
        Entity entity,
        Action action,
        ContractEventHook hook,
        IReadOnlyList<Parameter> parameters,
        Node subject) {
        var arguments = new List<Node>();
        if (hook.Payload is not { } payload)
            return arguments;
        foreach (var property in payload.Properties) {
            if (!TryResolveEventPayloadSource(domain, entity, action, property, out var source)) {
                throw new InvalidOperationException(
                    $"Contract event '{hook.Declaration.Name}' on {entity.Name}.{action.Name} cannot source payload field " +
                    $"'{property.Name}' of '{payload.Name}'. Add a matching action parameter or entity property.");
            }
            switch (source.Kind) {
                case ContractEventPayloadSourceKind.Parameter: {
                    var parameter = parameters.First(candidate =>
                        string.Equals(candidate.Name, source.Name, StringComparison.Ordinal));
                    arguments.Add(new Parameter(parameter.Name, parameter.TypeReference));
                    break;
                }
                case ContractEventPayloadSourceKind.ParameterProperty: {
                    var parameter = parameters.First(candidate =>
                        string.Equals(candidate.Name, source.Name, StringComparison.Ordinal));
                    arguments.Add(new Member(
                        new Parameter(parameter.Name, parameter.TypeReference),
                        source.PropertyName!));
                    break;
                }
                case ContractEventPayloadSourceKind.EntityProperty:
                    arguments.Add(new Member(subject, source.Name));
                    break;
                default:
                    throw new InvalidOperationException("Unknown contract event payload source kind.");
            }
        }
        return arguments;
    }

    /// <summary>Adds the public hook properties for an entity's contract events after the action-scope snapshot.</summary>
    private static void AddContractEventHookProperties(
        List<PropertyDefinitionNode> props, IReadOnlyList<ContractEventHook> hooks) {
        foreach (var hook in hooks) {
            props.Add(new PropertyDefinitionNode(
                hook.HandlerProperty,
                new OptionalTypeReference(new NamedTypeReference(hook.HandlerInterface)),
                Getter: new PropertyGetterDefinitionNode(),
                Setter: new PropertySetterDefinitionNode()));
        }
    }
}
