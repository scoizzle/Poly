using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Extensions.Storage;
using Poly.Extensions.CSharp;
using Poly.Interpretation;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (Handlers) — per-aggregate *Actions and *Queries services with direct
// constructor-injected DbContext, explicit per-action loading, and one standard EF unit of work.
public sealed partial class MinimalApiGenerator {
    private bool _handlersNeedLinq;
    private bool _handlersNeedSharedTransaction;

    /// <summary>The single generated handler file for a persistent domain, or null when the
    /// domain exposes neither actions, creates, nor policies.</summary>
    internal CompilationUnitNode? GenerateHandlersCompilationUnit(string dbContextName) {
        var types = new List<TypeDefinitionNode>();
        var hasActions = false;
        foreach (var entity in _entities) {
            var actions = GetBehaviorActions(entity)
                .GroupBy(action => action.Name, StringComparer.Ordinal)
                .Select(RepresentativeAction)
                .ToList();
            var createsDirectly = CreatesDirectHandy(entity);
            if ((actions.Count > 0 || createsDirectly) && BuildActionsType(entity, actions, dbContextName, createsDirectly) is { } actionsType) {
                types.Add(actionsType);
                hasActions = true;
            }
            if (Refusal is not null)
                return null;
            var policies = PolicyNamesOf(entity);
            if (policies.Count > 0)
                types.Add(BuildQueriesType(entity, policies, dbContextName));
        }
        if (types.Count == 0)
            return null;
        if (hasActions)
            types.Add(BuildHandlerSupportType());
        if (BuildSubscriberLoaderType(dbContextName) is { } loader)
            types.Add(loader);
        var usings = new List<string> {
            "System.Threading",
            "System.Threading.Tasks",
            "Microsoft.EntityFrameworkCore",
            "Poly.Runtime",
        };
        if (_handlersNeedSharedTransaction)
            usings.Add("Microsoft.EntityFrameworkCore.Storage");
        if (_restoresSubscribers || _handlersNeedLinq)
            usings.Insert(0, "System.Linq");
        return new CompilationUnitNode(
            Usings: usings,
            Namespace: CSharpEmit.CSharpNamespace(_domain),
            Types: types,
            TopLevelStatements: null);
    }

    internal string RenderHandlers(string dbContextName) {
        var unit = GenerateHandlersCompilationUnit(dbContextName);
        return unit is null
            ? ""
            : new CSharpWriter(
                    DomainSessionEmitExtensions.MemberNameMap(_domain),
                    CSharpEmit.CSharpNamespace(_domain),
                    CSharpEmit.DomainTypeNames(_domain))
                .Write(unit);
    }

    private bool CreatesDirectHandy(Entity entity) =>
        GetStorageEntity(entity).IsRoot
        && CreatesDirectly(_entities, entity, GetCreateSlots(entity), _storageLookup, _domain, _analysis);

    internal IReadOnlyList<string> HandlerTypeNames() {
        var names = new List<string>();
        foreach (var entity in _entities) {
            var actions = GetBehaviorActions(entity)
                .GroupBy(action => action.Name, StringComparer.Ordinal)
                .Select(RepresentativeAction)
                .ToList();
            if (actions.Count > 0 || CreatesDirectHandy(entity))
                names.Add($"{entity.Name}Actions");
            if (PolicyNamesOf(entity).Count > 0)
                names.Add($"{entity.Name}Queries");
        }
        return names;
    }

    private sealed record EventActionSubscription(
        ContractBinding Binding,
        ContractEventSubscriberPlan Plan,
        Poly.DomainModeling.Ontology.Action Definition,
        IReadOnlyList<Poly.DomainModeling.Ontology.Action> Variants);

    private EventActionSubscription? FindEventActionSubscription(Entity entity, BehaviorAction action) {
        if (!DomainAccess.WorkspaceDomainApi(_domain))
            return null;
        foreach (var binding in _domain.ContractBindings) {
            if (!string.Equals(binding.ActionName, action.Name, StringComparison.Ordinal))
                continue;
            var contract = _domain.ImportedContracts.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, binding.ContractName, StringComparison.Ordinal));
            if (contract is null)
                continue;
            var endpoint = contract.Endpoints.FirstOrDefault(candidate =>
                candidate.Kind == ContractEndpointKind.Event
                && (string.Equals(candidate.Name, binding.EndpointName, StringComparison.Ordinal)
                    || string.Equals(candidate.SourceName ?? candidate.Name, binding.EndpointName, StringComparison.Ordinal)));
            if (endpoint is null)
                continue;
            var variants = entity.Actions
                .Concat(entity.Stages.SelectMany(stage => stage.Actions))
                .Where(candidate => string.Equals(candidate.Name, action.Name, StringComparison.Ordinal))
                .ToList();
            if (variants.Count == 0)
                continue;
            var plan = ContractEventSubscriberAnalysis.Analyze(_domain, binding, entity, variants);
            if (plan.ReceiverScope == ContractEventReceiverScope.Unidentified) {
                throw new InvalidOperationException(
                    $"Event binding '{binding.Name}' on domain '{_domain.Name}' does not identify its receiver for action '{entity.Name}.{action.Name}'; analysis must reject it before generation.");
            }
            return new EventActionSubscription(binding, plan, variants[0], variants);
        }
        return null;
    }

    private Node InternalEventDtoType(ContractBinding binding) =>
        new NamedTypeReference(InternalEventFacts.InternalEventTypeName(_domain, binding));

    private Poly.DomainModeling.Ontology.ValueType? FindSubscriberPayloadType(ContractBinding binding, string payloadTypeName) {
        var contract = _domain.ImportedContracts.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, binding.ContractName, StringComparison.Ordinal));
        return contract?.Types.FirstOrDefault(type => string.Equals(type.Name, payloadTypeName, StringComparison.Ordinal))
            ?? _domain.Types.OfType<Poly.DomainModeling.Ontology.ValueType>().FirstOrDefault(type =>
                string.Equals(type.Name, payloadTypeName, StringComparison.Ordinal));
    }

    private Node BuildPublicPayloadFromInternalEvent(
        ContractBinding binding,
        ContractEventSubscriberPlan plan,
        Poly.DomainModeling.Ontology.Action definition,
        Node internalEvent) {
        var payloadTypeName = definition.Parameters.FirstOrDefault(parameter =>
                string.Equals(parameter.Name, binding.LocalParameterName, StringComparison.Ordinal))?.Type.TypeName
            ?? plan.PayloadTypeName;
        var payloadType = HandlerParameterType(payloadTypeName);
        var valueType = FindSubscriberPayloadType(binding, plan.PayloadTypeName);
        if (valueType is null)
            return new Default(payloadType);
        var assignments = new List<WithMemberAssignment>();
        foreach (var property in valueType.Properties) {
            var field = plan.Fields.FirstOrDefault(candidate =>
                    string.Equals(candidate.SourceMemberName, property.Name, StringComparison.Ordinal))
                ?? plan.Fields.FirstOrDefault(candidate =>
                    string.Equals(candidate.DomainName, property.Name, StringComparison.Ordinal));
            Node value = field is not null
                ? new Member(internalEvent, field.MemberName)
                : new NullForgiving(new Default());
            assignments.Add(new WithMemberAssignment(ContractValueShape.PropertyName(property.Name), value));
        }
        return assignments.Count == 0
            ? new Default(payloadType)
            : new WithExpression(new Default(payloadType), assignments);
    }

    private static Node DefaultArgument() => new NullForgiving(new Default());

    private static AttributeNode SuppressUnusedPayloadParameter() => new(
        "System.Diagnostics.CodeAnalysis.SuppressMessage(\"Style\", \"IDE0060:Remove unused parameter\", Justification = \"Generated internal event-handler signature carries the internal propagation payload.\")",
        []);

    private MethodDefinitionNode? BuildStatelessEventHandlerMethod(
        Entity entity, BehaviorAction action, EventActionSubscription subscription) {
        var definition = subscription.Definition;
        var binding = subscription.Binding;
        var publicPayload = BuildPublicPayloadFromInternalEvent(
            binding, subscription.Plan, definition, new Variable("payload"));
        var arguments = new List<Node>();
        foreach (var parameter in action.Parameters)
            arguments.Add(string.Equals(parameter.Name, binding.LocalParameterName, StringComparison.Ordinal)
                ? publicPayload
                : DefaultArgument());
        var call = new Invoke(
            new Member(new NamedTypeReference(entity.Name), StatelessActionFacts.EntityMethodName(definition.Name)),
            [.. arguments]);
        var method = new MethodDefinitionNode(
            $"__Event{DomainTypeMapping.ToPascalCase(action.Name)}",
            new NamedTypeReference("DomainResult", "Poly.Runtime"),
            [new Parameter("payload", InternalEventDtoType(binding))],
            new Block([new Return(call)]),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Public);
        return subscription.Plan.Fields.Count == 0
            ? method with { Attributes = [SuppressUnusedPayloadParameter()] }
            : method;
    }

    private static Node SuccessExpression(Node returnType, bool isVoid) => isVoid
        ? new Invoke(new Member(returnType, "Success"))
        : new Invoke(new Member(returnType, "Success"), new NullForgiving(new Default()));

    private MethodDefinitionNode? BuildInternalEventStatefulMethod(
        Entity entity,
        BehaviorAction action,
        EventActionSubscription subscription,
        IReadOnlyDictionary<string, ContractDependency> dependencies) {
        var definition = subscription.Definition;
        var binding = subscription.Binding;
        var plan = subscription.Plan;
        if (plan.ReceiverScope == ContractEventReceiverScope.Unidentified) {
            throw new InvalidOperationException(
                $"Event binding '{binding.Name}' on domain '{_domain.Name}' does not identify its receiver for action '{entity.Name}.{action.Name}'; analysis must reject it before generation.");
        }
        var isVoid = action.IsVoid || action.ResultTypeName is null;
        var returnType = isVoid
            ? new NamedTypeReference("DomainResult", "Poly.Runtime")
            : new NamedTypeReference("DomainResult", "Poly.Runtime",
                TypeArguments: [HandlerParameterType(action.ResultTypeName!)]);
        var taskType = new NamedTypeReference(TaskTypeName, TypeArguments: [returnType]);
        var parameters = new List<Parameter> {
            new("payload", InternalEventDtoType(binding)),
            CancellationTokenParameter(),
        };
        var locals = new List<Node>();
        var nodes = new List<Node>();
        var carriedFields = InternalEventFacts.CarriedPayloadFieldNames(plan);
        var payloadName = binding.LocalParameterName;
        var canUseAuthoredPayloadName = payloadName is not ("payload" or "ct" or "db" or "result" or "entity" or "entities" or "failure" or "x");
        var publicPayload = new Variable(canUseAuthoredPayloadName ? payloadName : "__publicPayload");
        locals.Add(publicPayload);
        nodes.Add(new Assignment(publicPayload,
            BuildPublicPayloadFromInternalEvent(binding, plan, definition, new Variable("payload"))));
        if (canUseAuthoredPayloadName) {
            // ValuePayloadGuardWriter references the authored payload parameter name; use it as the
            // local so the pre-query guard preamble and the entity action variant guard the same fields.
            nodes.AddRange(ValuePayloadGuardWriter.Guards(
                entity, definition, _domain, _analysis, returnType, carriedFields));
        }

        var store = GetStorageEntity(entity);
        var key = RouteKeyFor(store);
        Node query = DbMember(Pluralizer.Pluralize(entity.Name));
        if (plan.ReceiverScope == ContractEventReceiverScope.Filtered) {
            Node? predicate = null;
            foreach (var filter in plan.ReceiverFilters) {
                var field = plan.Fields.FirstOrDefault(candidate =>
                        string.Equals(candidate.DomainName, filter.PayloadMemberName, StringComparison.Ordinal))
                    ?? plan.Fields.FirstOrDefault(candidate =>
                        string.Equals(candidate.MemberName, filter.PayloadMemberName, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException(
                        $"Subscriber filter for '{filter.EntityPropertyName}' names payload member '{filter.PayloadMemberName}' that the internal DTO does not carry.");
                Node condition = new Equal(
                    new Member(new Variable("x"), filter.EntityPropertyName),
                    new Member(new Variable("payload"), field.MemberName));
                predicate = predicate is null
                    ? condition
                    : new Poly.AbstractSyntax.Nodes.And(predicate, condition);
            }
            query = new Invoke(new Member(query, "Where"),
                new Lambda([new Parameter("x")], predicate!));
        }
        var reads = ReadsOf(entity, action);
        var thisReads = reads.Roots.FirstOrDefault(root => root.Name == "this")?.Children ?? [];
        query = BuildLoadedQuery(query, entity.Name, thisReads,
            guardIncludes: null, noTracking: IsReadOnlyBehaviorAction(entity, action));
        Node keyExpression = key.Property is { } keyProperty
            ? new Member(new Variable("x"), keyProperty.Name)
            : new Invoke(new Member(new NamedTypeReference("Microsoft.EntityFrameworkCore.EF"), "Property"),
                new Variable("x"), new Constant(DbContextGenerator.ShadowKeyName(entity, store))) {
                TypeArguments = [ClrTypeNode(key.ClrType)],
            };
        query = new Invoke(new Member(query, "OrderBy"),
            new Lambda([new Parameter("x")], keyExpression));
        _handlersNeedLinq = true;
        var entities = new Variable("entities");
        locals.Add(entities);
        nodes.Add(new Assignment(entities, ConfiguredAwait(new Invoke(
            new Member(query, "ToListAsync"), new Variable("ct")))));
        var zeroRows = plan.ReceiverScope == ContractEventReceiverScope.Filtered
            ? FailureReturn(returnType, "MissingTarget",
                new Constant($"{entity.Name} not found."),
                new Constant($"{entity.Name}.{action.Name}"))
            : new Return(SuccessExpression(returnType, isVoid));
        nodes.Add(new IfStatement(
            new Equal(new Member(entities, "Count"), new Constant(0)),
            new Block([zeroRows])));

        var sharesTransaction = DomainModuleLowering.ActionDispatchesContractEventHook(_domain, entity, action.Name);
        if (sharesTransaction)
            _handlersNeedSharedTransaction = true;
        var actionNodes = new List<Node>();
        var actionLocals = new List<Node>();
        var authored = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var parameter in action.Parameters) {
            authored[parameter.Name] = string.Equals(parameter.Name, binding.LocalParameterName, StringComparison.Ordinal)
                ? (Node)publicPayload
                : DefaultArgument();
        }
        if (TryBuildActionInvokeArguments(entity, action, authored, dependencies) is not { } invokeArgs)
            return null;
        var entityVariable = new Variable("entity");
        var resultVariable = new Variable("result");
        var loopBody = new Block([
            new Assignment(resultVariable, new Invoke(
                new Member(entityVariable, InternalEventFacts.EntityActionMethodName(action.Name)),
                [.. invokeArgs])),
            new IfStatement(
                new Poly.AbstractSyntax.Nodes.Not(new Member(resultVariable, "IsSuccess")),
                new Block([new Return(resultVariable)])),
        ], [resultVariable]);
        actionNodes.Add(new ForEachLoop(entityVariable, entities, loopBody));

        if (!IsActionReadOnly(entity, action)) {
            var failure = new Variable("failure") {
                DeclaredType = new OptionalTypeReference(new NamedTypeReference("DomainFailure", "Poly.Runtime")),
            };
            if (sharesTransaction)
                actionLocals.Add(failure);
            else
                locals.Add(failure);
            actionNodes.Add(new Assignment(failure, SharedSaveCall(entity, new Constant(null!), new Variable("ct"))));
            actionNodes.Add(new IfStatement(
                new NotEqual(failure, new Constant(null!)),
                new Block([new Return(new Invoke(new Member(returnType, "Failure"), failure))])));
        }
        actionNodes.Add(new Return(SuccessExpression(returnType, isVoid)));
        if (sharesTransaction) {
            var lambda = new Lambda([], new Block(actionNodes, actionLocals)) { IsAsync = true };
            var call = new Invoke(
                new Member(new NamedTypeReference(HandlerSupportName()), "RunEventTransactionAsync"),
                [Db, lambda, new Variable("ct")]);
            if (!isVoid)
                call = call with { TypeArguments = [HandlerParameterType(action.ResultTypeName!)] };
            nodes.Add(new Return(ConfiguredAwait(call)));
        }
        else {
            nodes.AddRange(actionNodes);
        }
        var method = new MethodDefinitionNode(
            $"__Event{DomainTypeMapping.ToPascalCase(action.Name)}Async",
            taskType,
            parameters,
            new Block(nodes, locals),
            IsAsync: true);
        return plan.Fields.Count == 0
            ? method with { Attributes = [SuppressUnusedPayloadParameter()] }
            : method;
    }

    private static IReadOnlyList<string> PolicyNamesOf(Entity entity) =>
        [.. entity.Policies
            .Concat(entity.Stages.SelectMany(stage => stage.Policies))
            .Where(policy => !policy.IsInlineGuard)
            .Select(policy => policy.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)];

    private TypeDefinitionNode? BuildActionsType(Entity entity, IReadOnlyList<BehaviorAction> actions, string dbContextName, bool createsDirectly) {
        var methods = new List<MethodDefinitionNode>();
        if (createsDirectly && BuildCreateHandlerMethod(entity, dbContextName) is { } createMethod)
            methods.Add(createMethod);
        var dependencies = ContractDependenciesOf(entity, actions);
        var guardStateTypes = new List<TypeDefinitionNode>();
        foreach (var action in actions) {
            if (BuildActionHandlerMethod(entity, action, dbContextName, dependencies, guardStateTypes) is { } method)
                methods.Add(method);
            if (Refusal is not null)
                return null;
            if (FindEventActionSubscription(entity, action) is { } subscription) {
                if (subscription.Plan.IsStateless) {
                    if (BuildStatelessEventHandlerMethod(entity, action, subscription) is { } statelessMethod)
                        methods.Add(statelessMethod);
                }
                else if (BuildInternalEventStatefulMethod(entity, action, subscription, dependencies) is { } eventMethod) {
                    methods.Add(eventMethod);
                }
                if (Refusal is not null)
                    return null;
            }
        }
        if (methods.Count == 0)
            return null;
        return HandlerType($"{entity.Name}Actions", dbContextName, methods, dependencies.Values.ToList(), guardStateTypes);
    }

    private TypeDefinitionNode BuildQueriesType(Entity entity, IReadOnlyList<string> policies, string dbContextName) {
        var methods = new List<MethodDefinitionNode>();
        foreach (var policy in policies)
            methods.Add(BuildPolicyQueryMethod(entity, policy));
        return HandlerType($"{entity.Name}Queries", dbContextName, methods);
    }

    private TypeDefinitionNode HandlerType(string name, string dbContextName, List<MethodDefinitionNode> methods,
        IReadOnlyList<ContractDependency>? dependencies = null,
        IReadOnlyList<TypeDefinitionNode>? nestedTypes = null) {
        var dbType = new NamedTypeReference(dbContextName);
        var dbParam = new Parameter("db", dbType);
        var dbField = new Variable("_db");
        var parameters = new List<Parameter> { dbParam };
        var body = new List<Node> { new Assignment(dbField, dbParam) };
        var fields = new List<FieldDefinitionNode> {
            new("_db", dbType, IsReadOnly: true, AccessModifier: Poly.Introspection.AccessModifier.Private),
        };
        foreach (var dependency in dependencies ?? []) {
            var type = new OptionalTypeReference(new NamedTypeReference(dependency.InterfaceName));
            var parameter = new Parameter(dependency.ParameterName, type, new Constant(null!));
            parameters.Add(parameter);
            body.Add(new Assignment(new Variable(dependency.FieldName), parameter));
            fields.Add(new FieldDefinitionNode(dependency.FieldName, type, IsReadOnly: true,
                AccessModifier: Poly.Introspection.AccessModifier.Private));
        }
        return new TypeDefinitionNode(
            name,
            Constructors: [
                new ConstructorDefinitionNode(
                    Parameters: parameters,
                    Body: new Block(body))
            ],
            Fields: fields,
            Methods: methods,
            AccessModifier: DomainAccess.WorkspaceDomainApi(_domain)
                ? Poly.Introspection.AccessModifier.Public
                : Poly.Introspection.AccessModifier.Internal) {
            IsSealed = true,
            BlankLineBetweenMembers = true,
            NestedTypes = nestedTypes is { Count: > 0 } ? nestedTypes : null,
        };
    }

    private static TypeDefinitionNode BuildGuardStateType(string name, int count) {
        var boolType = TypeReference.To(typeof(bool));
        return new TypeDefinitionNode(
            name,
            PrimaryConstructorParameters: [.. Enumerable.Range(0, count).Select(index => new Parameter($"G{index}", boolType))],
            Semantics: new TypeDefinitionSemantics(
                TypeDefinitionMutability.Immutable,
                TypeDefinitionEqualitySemantics.Value),
            AccessModifier: Poly.Introspection.AccessModifier.Private) {
            IsSealed = true,
        };
    }

    private static bool EmitClientGuardCheck(List<Node> nodes, List<Node> locals, Node returnType, SqlGuardTerm term) {
        if (term.ClientCondition is not { } condition)
            throw new InvalidOperationException("Client-only guard has no lowered condition.");
        nodes.AddRange(condition.Statements);
        foreach (var variable in condition.Variables)
            locals.Add(variable);
        if (condition.Value is Constant { Value: true })
            return false;
        if (condition.Value is Constant { Value: false }) {
            nodes.Add(GuardFailureReturn(returnType, term));
            return true;
        }
        nodes.Add(new IfStatement(
            new Poly.AbstractSyntax.Nodes.Not(condition.Value),
            new Block([GuardFailureReturn(returnType, term)])));
        return false;
    }

    private static Variable Db => new("_db");
    private static Member DbMember(string name) => new(Db, name);

    private string TaskTypeName => _entities.Any(e => string.Equals(e.Name, "Task", StringComparison.Ordinal))
        ? "System.Threading.Tasks.Task"
        : "Task";

    private string CancellationTokenTypeName => _entities.Any(e => string.Equals(e.Name, "CancellationToken", StringComparison.Ordinal))
        ? "System.Threading.CancellationToken"
        : "CancellationToken";

    private Parameter CancellationTokenParameter() =>
        new("ct", new NamedTypeReference(CancellationTokenTypeName), new Default());

    /// <summary>Every non-optional reference/Text action parameter is guarded before any query, in model
    /// declaration order; contract value/reference structs, enums and value types cannot be null. An entity
    /// reference parameter's guard tests the handler's key parameter instead of an entity instance.</summary>
    private IReadOnlyList<(Property Parameter, string VariableName)> RequiredEntryGuardParametersForHandler(
        Poly.DomainModeling.Ontology.Action action, IReadOnlyDictionary<string, string> entityRefKeyParameters) {
        var result = new List<(Property Parameter, string VariableName)>();
        foreach (var parameter in action.Parameters) {
            if (parameter.Constraints.Any(static constraint =>
                    constraint is Poly.DomainModeling.Ontology.Constraints.OptionalConstraint))
                continue;
            if (IsValuePayloadType(parameter.Type.TypeName)
                || _domain.ImportedContracts.SelectMany(contract => contract.EntityKeys)
                    .Any(key => string.Equals(key.ReferenceTypeName, parameter.Type.TypeName, StringComparison.Ordinal))
                || _enumLookup.ContainsKey(parameter.Type.TypeName)
                || TypeMappingRegistry.IsNonNullableClrValueType(StorageTypeName(parameter.Type.TypeName)))
                continue;
            var variableName = entityRefKeyParameters.TryGetValue(parameter.Name, out var keyParameterName)
                ? keyParameterName
                : parameter.Name;
            result.Add((parameter, variableName));
        }
        return result;
    }

    private MethodDefinitionNode? BuildCreateHandlerMethod(Entity entity, string dbContextName) {
        var store = GetStorageEntity(entity);
        var key = RouteKeyFor(store);
        var plan = CreateHandlerPlanFor(entity);
        var handlerParams = plan.Parameters;
        var parameters = new List<Parameter>(handlerParams) { CancellationTokenParameter() };
        var byName = handlerParams.ToDictionary(p => p.Name, StringComparer.Ordinal);
        string ParamName(string slotName) {
            var camel = DomainTypeMapping.ToCamelCase(slotName);
            if (byName.ContainsKey(camel))
                return camel;
            return byName.Keys.FirstOrDefault(name => string.Equals(name, camel, StringComparison.OrdinalIgnoreCase)) ?? camel;
        }
        var entityRefsBySlot = plan.EntityRefs.ToDictionary(r => r.SlotParameterName, StringComparer.Ordinal);
        Node Scalar(Property prop) => new Variable(ParamName(prop.Name));
        Node Link(CreateSlot slot) {
            var slotName = DomainTypeMapping.ToCamelCase(slot.Name);
            return entityRefsBySlot.TryGetValue(slotName, out var entityRef)
                ? new Variable(entityRef.LocalName)
                : new Constant(null!);
        }
        var callArgs = BuildCreateCallArgs(entity, Scalar, Link, passAllScalars: true)
            .Select(arg => arg is Variable { Name: "db" } ? (Node)Db : arg)
            .ToList();
        var resultVar = new Variable("result");
        var failureVar = new Variable("failure");
        var resultType = new NamedTypeReference("DomainResult", "Poly.Runtime",
            TypeArguments: [new NamedTypeReference(entity.Name)]);
        var locals = new List<Node>();
        var nodes = new List<Node>();
        var createReads = plan.EntityRefs.Count == 0 ? null : ReadsOfCreate(entity);
        if (createReads is not null) {
            var loadedRoots = new HashSet<string>(StringComparer.Ordinal) { "this" };
            foreach (var entityRef in plan.EntityRefs)
                if (entityRef.IsRequired)
                    loadedRoots.Add(entityRef.SlotParameterName);
            RequireEveryRootLoaded(createReads, loadedRoots);
        }
        // Entity-reference create parameters arrive as their target's route key. Resolve each one
        // inside this DbContext and hand the module's Create the tracked target, never a caller's
        // detached graph, so DbSet.Add only adds the new root and references the existing row.
        foreach (var entityRef in plan.EntityRefs) {
            var keyValue = new Variable(entityRef.KeyParameterName);
            var localVar = new Variable(entityRef.LocalName);
            locals.Add(localVar);
            if (!entityRef.IsRequired) {
                nodes.Add(new Assignment(localVar, new Conditional(
                    new Equal(keyValue, new Constant(null!)),
                    new Constant(null!),
                    BuildCreateEntityRefLoad(entityRef, createReads!))));
                nodes.Add(new IfStatement(
                    new Poly.AbstractSyntax.Nodes.And(
                        new NotEqual(keyValue, new Constant(null!)),
                        new Equal(localVar, new Constant(null!))),
                    new Block([FailureReturn(resultType, "MissingTarget",
                        new Constant($"{entityRef.Target.Name} not found."),
                        new Constant($"{entityRef.Target.Name}.{entityRef.Key.Name}"))])));
            }
            else {
                nodes.Add(new IfStatement(
                    new Equal(keyValue, new Constant(null!)),
                    new Block([FailureReturn(resultType, "Required",
                        new Constant($"'{entityRef.Slot.Name}' is required."),
                        new Constant($"{entity.Name}.{entityRef.Slot.Name}"))])));
                nodes.Add(new Assignment(localVar, BuildCreateEntityRefLoad(entityRef, createReads!)));
                nodes.Add(new IfStatement(
                    new Equal(localVar, new Constant(null!)),
                    new Block([FailureReturn(resultType, "MissingTarget",
                        new Constant($"{entityRef.Target.Name} not found."),
                        new Constant($"{entityRef.Target.Name}.{entityRef.Key.Name}"))])));
            }
        }
        nodes.AddRange(RestoreSubscribersCall(MovesOfCreate(entity)));
        nodes.AddRange([
            new Assignment(resultVar, new Invoke(
                new Member(new NamedTypeReference(entity.Name), "Create"), [.. callArgs])),
            new IfStatement(
                new Poly.AbstractSyntax.Nodes.Not(new Member(resultVar, "IsSuccess")),
                new Block([new Return(resultVar)])),
            new Invoke(
                new Member(DbMember(Pluralizer.Pluralize(entity.Name)), "Add"),
                new Member(resultVar, "Value")),
        ]);
        Node keyExpr = key.Property is { } keyProp
            ? new Member(new Member(resultVar, "Value"), keyProp.Name)
            : new Member(resultVar, "Value");
        nodes.Add(new Assignment(failureVar, SharedSaveCall(entity, keyExpr, new Variable("ct"))));
        nodes.Add(new Return(new Conditional(
            new Equal(failureVar, new Constant(null!)),
            resultVar,
            new Invoke(new Member(resultType, "Failure"), failureVar))));
        return new MethodDefinitionNode(
            CreateHandlerMethodName(entity),
            new NamedTypeReference(TaskTypeName, TypeArguments: [resultType]),
            parameters,
            new Block(nodes, [.. locals, resultVar, failureVar]),
            IsAsync: true);
    }

    private string CreateHandlerMethodName(Entity entity) =>
        GetBehaviorActions(entity).Any(a => string.Equals(a.Name, "Create", StringComparison.Ordinal))
            ? $"Create{entity.Name}Async"
            : "CreateAsync";

    private sealed record CreateHandlerPlan(
        IReadOnlyList<Parameter> Parameters,
        IReadOnlyList<CreateEntityRefParameter> EntityRefs);

    private sealed record CreateEntityRefParameter(
        CreateSlot Slot,
        string SlotParameterName,
        string LocalName,
        Entity Target,
        StorageEntity Store,
        RouteKey Key,
        string KeyParameterName,
        bool IsRequired);

    private CreateHandlerPlan CreateHandlerPlanFor(Entity entity) {
        var refSlots = GetCreateSlots(entity)
            .Where(static slot => slot.Shape == CreateSlotShape.Reference)
            .GroupBy(slot => DomainTypeMapping.ToCamelCase(slot.Name), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var raw = new List<(string Name, Node? Type, CreateSlot? Slot)>();
        var method = ModuleMethod(entity, "Create");
        if (method?.Parameters is { Count: > 0 } moduleParameters) {
            foreach (var parameter in moduleParameters) {
                if (string.Equals(parameter.Name, "db", StringComparison.Ordinal) || IsStoragePortType(parameter.TypeReference))
                    continue;
                refSlots.TryGetValue(parameter.Name, out var slot);
                raw.Add((parameter.Name, parameter.TypeReference, slot));
            }
        }
        else {
            foreach (var slot in GetCreateSlots(entity)) {
                if (slot.Kind is CreateSlotKind.Generated or CreateSlotKind.ActionInitialized)
                    continue;
                var name = DomainTypeMapping.ToCamelCase(slot.Name);
                if (slot.Shape == CreateSlotShape.Scalar) {
                    var clr = GetClrTypeName(slot.Type.TypeName);
                    var requiredValue = slot.Kind == CreateSlotKind.Required && clr is not ("string" or "byte[]");
                    raw.Add((name, requiredValue ? ClrTypeNode(clr) : NullableClrTypeNode(clr), null));
                }
                else if (slot.Shape == CreateSlotShape.Reference) {
                    raw.Add((name, new OptionalTypeReference(new NamedTypeReference(slot.Type.TypeName)), slot));
                }
            }
        }
        var takenParameterNames = new HashSet<string>(StringComparer.Ordinal) { "ct" };
        var takenLocalNames = new HashSet<string>(StringComparer.Ordinal) { "ct", "result", "failure", "db" };
        foreach (var entry in raw) {
            if (entry.Slot is null) {
                takenParameterNames.Add(entry.Name);
                takenLocalNames.Add(entry.Name);
            }
        }
        var parameters = new List<Parameter>();
        var entityRefs = new List<CreateEntityRefParameter>();
        foreach (var entry in raw) {
            if (entry.Slot is null) {
                parameters.Add(new Parameter(entry.Name, entry.Type));
                continue;
            }
            var slot = entry.Slot;
            var target = _entities.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, slot.Type.TypeName, StringComparison.Ordinal))
                ?? throw new InvalidOperationException(
                    $"Entity '{entity.Name}.Create' has entity-reference slot '{slot.Name}' of unknown entity '{slot.Type.TypeName}'.");
            var targetStore = _storageLookup[target.Name];
            var targetKey = RouteKeyFor(targetStore);
            var preferredKeyName = DomainTypeMapping.ToCamelCase(CreateLinkMemberName(slot.Name));
            var keyParameterName = preferredKeyName;
            for (var suffix = 2; !takenParameterNames.Add(keyParameterName); suffix++)
                keyParameterName = preferredKeyName + suffix;
            takenLocalNames.Add(keyParameterName);
            var localName = FreshLocal(takenLocalNames, entry.Name);
            parameters.Add(new Parameter(keyParameterName, NullableClrTypeNode(targetKey.ClrType)));
            entityRefs.Add(new CreateEntityRefParameter(
                slot, entry.Name, localName, target, targetStore, targetKey, keyParameterName,
                slot.Kind == CreateSlotKind.Required));
        }
        return new CreateHandlerPlan(parameters, entityRefs);
    }

    private Node BuildCreateEntityRefLoad(CreateEntityRefParameter entityRef, ActionReads reads) {
        var parameterReads = reads.Roots.FirstOrDefault(root =>
            string.Equals(root.Name, entityRef.SlotParameterName, StringComparison.Ordinal))?.Children ?? [];
        var query = BuildLoadedQuery(DbMember(Pluralizer.Pluralize(entityRef.Target.Name)),
            entityRef.Target.Name, parameterReads);
        var predicate = RouteKeyPredicate(
            entityRef.Target, entityRef.Store, entityRef.Key, new Variable("x"), new Variable(entityRef.KeyParameterName));
        return ConfiguredAwait(new Invoke(
            new Member(query, "SingleOrDefaultAsync"),
            new Lambda([new Parameter("x")], predicate),
            new Variable("ct")));
    }

    private MethodDefinitionNode? BuildActionHandlerMethod(Entity entity, BehaviorAction action, string dbContextName,
        IReadOnlyDictionary<string, ContractDependency> dependencies, ICollection<TypeDefinitionNode> guardStateTypes) {
        var detachedReturn = PlanDetachedCreateReturn(entity, action);
        if (Refusal is not null)
            return null;
        var store = GetStorageEntity(entity);
        var key = RouteKeyFor(store);
        var takenNames = new HashSet<string>(StringComparer.Ordinal) { "ct" };
        foreach (var actionParameter in action.Parameters)
            takenNames.Add(actionParameter.Name);
        var keyParamName = key.Name;
        while (!takenNames.Add(keyParamName))
            keyParamName += "Key";
        var parameters = new List<Parameter> {
            new(keyParamName, ClrTypeNode(key.ClrType)),
        };
        var actionParamNodes = new List<Parameter>();
        var entityRefParameters = new List<EntityRefHandlerParameter>();
        var entityRefKeyParameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in action.Parameters) {
            if (parameter.IsEntityRef) {
                var target = _entities.FirstOrDefault(e =>
                    string.Equals(e.Name, parameter.DomainType, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException(
                        $"Action '{entity.Name}.{action.Name}' has entity-reference parameter '{parameter.Name}' of unknown entity '{parameter.DomainType}'.");
                var targetStore = _storageLookup[parameter.DomainType];
                var targetKey = RouteKeyFor(targetStore);
                var preferredName = DomainTypeMapping.ToCamelCase(ActionDtoPropertyName(parameter));
                var keyParameterName = preferredName;
                for (var suffix = 2; !takenNames.Add(keyParameterName); suffix++)
                    keyParameterName = preferredName + suffix;
                var keyParameter = new Parameter(keyParameterName, NullableClrTypeNode(targetKey.ClrType));
                parameters.Add(keyParameter);
                actionParamNodes.Add(new Parameter(parameter.Name, HandlerParameterType(parameter.DomainType)));
                entityRefKeyParameters[parameter.Name] = keyParameterName;
                entityRefParameters.Add(new EntityRefHandlerParameter(
                    parameter, target, targetStore, targetKey, keyParameterName, parameter.IsRequired));
                continue;
            }
            var parameterNode = new Parameter(parameter.Name, HandlerParameterType(parameter.DomainType));
            parameters.Add(parameterNode);
            actionParamNodes.Add(parameterNode);
        }
        var ct = CancellationTokenParameter();
        parameters.Add(ct);

        var returnType = action.IsVoid || action.ResultTypeName is null
            ? new NamedTypeReference("DomainResult", "Poly.Runtime")
            : new NamedTypeReference("DomainResult", "Poly.Runtime",
                TypeArguments: [HandlerParameterType(action.ResultTypeName)]);
        var taskType = new NamedTypeReference(TaskTypeName, TypeArguments: [returnType]);
        var handlerMethodName = $"{DomainTypeMapping.ToPascalCase(action.Name)}Async";
        MethodDefinitionNode DefineHandler(Block body) => new(
            handlerMethodName,
            taskType,
            parameters,
            body,
            IsAsync: true);

        var locals = new List<Node>();
        var nodes = new List<Node>();
        var entityVar = new Variable("entity");
        var sharesTransaction = DomainModuleLowering.ActionDispatchesContractEventHook(_domain, entity, action.Name);
        if (sharesTransaction)
            _handlersNeedSharedTransaction = true;
        var actionNodes = new List<Node>();
        var actionLocals = new List<Node>();
        MethodDefinitionNode FinishAction() {
            if (sharesTransaction) {
                var lambda = new Lambda([], new Block(actionNodes, actionLocals)) { IsAsync = true };
                var call = new Invoke(
                    new Member(new NamedTypeReference(HandlerSupportName()), "RunEventTransactionAsync"),
                    [Db, lambda, new Variable("ct")]);
                if (!(action.IsVoid || action.ResultTypeName is null))
                    call = call with { TypeArguments = [HandlerParameterType(action.ResultTypeName!)] };
                nodes.Add(new Return(ConfiguredAwait(call)));
            }
            else {
                nodes.AddRange(actionNodes);
            }
            return DefineHandler(new Block(nodes, locals));
        }

        var safeGuards = FindSafeActionGuards(entity, action);
        if (safeGuards is not null)
            _handlersNeedLinq = true;
        var guardPlan = safeGuards is null ? FindActionGuardPlan(entity, action) : null;
        var actionDefinition = safeGuards?.Definition ?? guardPlan?.Definition;
        var leadingClientTerms = safeGuards is not null
            ? safeGuards.Terms.TakeWhile(term => term.ClientOnly).ToList()
            : guardPlan?.ClientTerms ?? [];
        var reads = safeGuards is null ? ReadsOf(entity, action) : ReadsOf(entity, action, safeGuards.IgnoredNodes);
        var thisReads = reads.Roots.FirstOrDefault(root => root.Name == "this")?.Children ?? [];
        var guardIncludes = safeGuards?.CollectionIncludes
            .Where(include => !thisReads.Any(node => string.Equals(node.Navigation, include.Navigation, StringComparison.Ordinal)))
            .ToList();
        var query = BuildLoadedQuery(DbMember(Pluralizer.Pluralize(entity.Name)), entity.Name, thisReads, guardIncludes,
            noTracking: IsReadOnlyBehaviorAction(entity, action));
        var keyParam = new Variable(keyParamName);
        var routePredicate = RouteKeyPredicate(entity, store, key, new Variable("x"), keyParam);
        var predicate = routePredicate;
        if (safeGuards is not null) {
            foreach (var guardTerm in safeGuards.Terms)
                if (!guardTerm.ClientOnly)
                    predicate = new Poly.AbstractSyntax.Nodes.And(predicate, guardTerm.Predicate!);
        }
        Node BuildEntityLoad() =>
            ConfiguredAwait(new Invoke(
                new Member(query, "SingleOrDefaultAsync"),
                new Lambda([new Parameter("x")], predicate),
                new Variable("ct")));
        var firstStateIndex = leadingClientTerms.Count;
        // The entity method checks value-type payloads first, then required references, then its
        // other guards; the handler runs the same preamble before any query so a bad payload never
        // loses to a client guard or a SQL/guard-state failure.
        if (actionDefinition is not null)
            nodes.AddRange(ValuePayloadGuardWriter.Guards(entity, actionDefinition, _domain, _analysis, returnType));
        if (actionDefinition is not null) {
            foreach (var (parameter, variableName) in RequiredEntryGuardParametersForHandler(actionDefinition, entityRefKeyParameters)) {
                nodes.Add(new IfStatement(
                    new Equal(new Variable(variableName), new Constant(null!)),
                    new Block([FailureReturn(returnType, "Required",
                        new Constant($"'{parameter.Name}' is required."),
                        new Constant($"{entity.Name}.{actionDefinition.Name}"))])));
            }
        }
        // Entity-reference action parameters arrive as their target's route key. Resolve each one inside
        // this DbContext, loading the navigations the action reads through it, so the domain action always
        // receives a tracked graph (a missing key is a typed MissingTarget, never a fabricated instance).
        var entityRefReads = entityRefParameters.Count == 0
            ? null
            : safeGuards is null ? reads : ReadsOf(entity, action);
        foreach (var entityRef in entityRefParameters) {
            var keyValue = new Variable(entityRef.KeyParameterName);
            var localVar = new Variable(entityRef.Parameter.Name);
            locals.Add(localVar);
            if (!entityRef.IsRequired) {
                nodes.Add(new Assignment(localVar, new Conditional(
                    new Equal(keyValue, new Constant(null!)),
                    new Constant(null!),
                    BuildEntityRefLoad(entityRef, entity, action, entityRefReads!))));
                nodes.Add(new IfStatement(
                    new Poly.AbstractSyntax.Nodes.And(
                        new NotEqual(keyValue, new Constant(null!)),
                        new Equal(new Variable(entityRef.Parameter.Name), new Constant(null!))),
                    new Block([FailureReturn(returnType, "MissingTarget",
                        new Constant($"{entityRef.Target.Name} not found."),
                        new Constant($"{entityRef.Target.Name}.{entityRef.Key.Name}"))])));
            }
            else {
                nodes.Add(new Assignment(localVar, BuildEntityRefLoad(entityRef, entity, action, entityRefReads!)));
                nodes.Add(new IfStatement(
                    new Equal(new Variable(entityRef.Parameter.Name), new Constant(null!)),
                    new Block([FailureReturn(returnType, "MissingTarget",
                        new Constant($"{entityRef.Target.Name} not found."),
                        new Constant($"{entityRef.Target.Name}.{entityRef.Key.Name}"))])));
            }
        }
        foreach (var term in leadingClientTerms) {
            if (EmitClientGuardCheck(nodes, locals, returnType, term))
                return DefineHandler(new Block(nodes, locals));
        }
        locals.Add(entityVar);
        nodes.Add(new Assignment(entityVar, BuildEntityLoad()));
        if (safeGuards is null) {
            nodes.Add(new IfStatement(
                new Equal(entityVar, new Constant(null!)),
                new Block([FailureReturn(returnType, "MissingTarget",
                    new Constant($"{entity.Name} not found."),
                    new Constant($"{entity.Name}.{key.Name}"))])));
        }
        else {
            var terms = safeGuards.Terms;
            var stateTerms = terms.Where(term => !term.ClientOnly).ToList();
            var guardTypeName = $"{DomainTypeMapping.ToPascalCase(entity.Name)}{DomainTypeMapping.ToPascalCase(action.Name)}GuardState";
            var guardStateVar = new Variable("guardState") {
                DeclaredType = stateTerms.Count == 1
                    ? new OptionalTypeReference(TypeReference.To(typeof(bool)))
                    : new OptionalTypeReference(new NamedTypeReference(guardTypeName)),
            };
            var guardedLocals = new List<Node> { guardStateVar };
            Node guardQuery = new Invoke(new Member(DbMember(Pluralizer.Pluralize(entity.Name)), "AsNoTracking"));
            guardQuery = new Invoke(new Member(guardQuery, "Where"),
                new Lambda([new Parameter("x")], routePredicate));
            Node guardProjection;
            if (stateTerms.Count == 1) {
                guardProjection = new TypeCast(
                    stateTerms[0].Predicate!,
                    new OptionalTypeReference(TypeReference.To(typeof(bool))));
            }
            else {
                guardStateTypes.Add(BuildGuardStateType(guardTypeName, stateTerms.Count));
                guardProjection = new New(new NamedTypeReference(guardTypeName),
                    [.. stateTerms.Select(term => term.Predicate!)]);
            }
            guardQuery = new Invoke(new Member(guardQuery, "Select"),
                new Lambda([new Parameter("x")], guardProjection));
            var guardedBody = new List<Node> {
                new Assignment(guardStateVar, ConfiguredAwait(new Invoke(
                    new Member(guardQuery, "SingleOrDefaultAsync"),
                    new Variable("ct")))),
                new IfStatement(
                    new Equal(guardStateVar, new Constant(null!)),
                    new Block([FailureReturn(returnType, "MissingTarget",
                        new Constant($"{entity.Name} not found."),
                        new Constant($"{entity.Name}.{key.Name}"))])),
            };
            var stateIndex = 0;
            var returnsImmediately = false;
            for (var i = firstStateIndex; i < terms.Count; i++) {
                var term = terms[i];
                if (term.ClientOnly) {
                    if (EmitClientGuardCheck(guardedBody, locals, returnType, term)) {
                        returnsImmediately = true;
                        break;
                    }
                    continue;
                }
                Node failed = stateTerms.Count == 1
                    ? new Poly.AbstractSyntax.Nodes.Not(new Member(guardStateVar, "Value"))
                    : new Poly.AbstractSyntax.Nodes.Not(new Member(guardStateVar, $"G{stateIndex}"));
                stateIndex++;
                guardedBody.Add(new IfStatement(failed, new Block([GuardFailureReturn(returnType, term)])));
            }
            // Every projected guard passed while the filtered load saw no row: the row changed between
            // the two reads. Retry once and report MissingTarget only if it is still absent, never a
            // guard failure when no guard failed. A constant-false client guard already returns, so
            // nothing after it is emitted (CS0162).
            if (!returnsImmediately) {
                guardedBody.Add(new Assignment(entityVar, BuildEntityLoad()));
                guardedBody.Add(new IfStatement(
                    new Equal(entityVar, new Constant(null!)),
                    new Block([FailureReturn(returnType, "MissingTarget",
                        new Constant($"{entity.Name} not found."),
                        new Constant($"{entity.Name}.{key.Name}"))])));
            }
            nodes.Add(new IfStatement(
                new Equal(entityVar, new Constant(null!)),
                new Block(guardedBody, guardedLocals)));
        }
        nodes.AddRange(RestoreSubscribersCall(MovesOfAction(entity, action.Name)));

        if (TryBuildActionInvokeArguments(entity, action, actionParamNodes, dependencies) is not { } invokeArgs)
            return null;
        var resultVar = new Variable("result");
        if (sharesTransaction)
            actionLocals.Add(resultVar);
        else
            locals.Add(resultVar);
        actionNodes.Add(new Assignment(resultVar, new Invoke(
            new Member(entityVar, action.Name), [.. invokeArgs])));
        if (IsActionReadOnly(entity, action)) {
            actionNodes.Add(new Return(resultVar));
            return FinishAction();
        }
        actionNodes.Add(new IfStatement(
            new Poly.AbstractSyntax.Nodes.Not(new Member(resultVar, "IsSuccess")),
            new Block([new Return(resultVar)])));

        if (!DomainAccess.WorkspaceDomainApi(_domain) && ActionNeedsRootBump(entity, action)) {
            actionNodes.Add(new Assignment(
                new Member(new Invoke(DbMember("Entry"), entityVar), "State"),
                new Member(new NamedTypeReference("EntityState"), "Modified")));
        }

        var failureVar = new Variable("failure") {
            DeclaredType = detachedReturn is { HasVoidVariants: true }
                ? new OptionalTypeReference(new NamedTypeReference("DomainFailure", "Poly.Runtime"))
                : null,
        };
        if (sharesTransaction)
            actionLocals.Add(failureVar);
        else
            locals.Add(failureVar);
        if (detachedReturn is { } detached) {
            // A by-type `create T` in an action returns a newly minted instance that is not attached
            // to the loaded entity. Add that root to the unit of work and attribute the save to its
            // own key, or the write is silently dropped while callers receive a phantom identity.
            var addDetached = new Invoke(
                new Member(DbMember(Pluralizer.Pluralize(detached.CreatedEntity.Name)), "Add"),
                new Member(resultVar, "Value"));
            var detachedKey = CreatedEntityKeyExpression(detached.CreatedEntity, new Member(resultVar, "Value"));
            if (detached.HasVoidVariants) {
                // A same-named void stage variant succeeds through the typed method with no value;
                // save the root for that branch instead of adding a null detached instance.
                actionNodes.Add(new IfStatement(
                    new NotEqual(new Member(resultVar, "Value"), new Constant(null!)),
                    new Block([
                        addDetached,
                        new Assignment(failureVar,
                            SharedSaveCall(detached.CreatedEntity, detachedKey, new Variable("ct"))),
                    ]),
                    new Block([
                        new Assignment(failureVar, SharedSaveCall(entity, keyParam, new Variable("ct"))),
                    ])));
            }
            else {
                actionNodes.Add(addDetached);
                actionNodes.Add(new Assignment(failureVar, SharedSaveCall(detached.CreatedEntity, detachedKey, new Variable("ct"))));
            }
        }
        else {
            actionNodes.Add(new Assignment(failureVar, SharedSaveCall(entity, keyParam, new Variable("ct"))));
        }
        var successReturn = resultVar;
        var failureReturn = action.IsVoid || action.ResultTypeName is null
            ? new Invoke(new Member(returnType, "Failure"), failureVar)
            : new Invoke(new Member(returnType, "Failure"), failureVar);
        actionNodes.Add(new Return(new Conditional(
            new Equal(failureVar, new Constant(null!)),
            successReturn,
            failureReturn)));

        return FinishAction();
    }

    /// <summary>
    /// An action that returns a by-type (detached) created root entity persists it by adding the
    /// returned value to its DbSet. Same-named void stage variants return no value and save the
    /// acting root; every typed variant must return the same detached created root, and a shape
    /// the handler cannot persist soundly (a discarded detached create, a non-root created type, a
    /// non-detached final producer, or a typed variant returning something else) is refused with a
    /// positioned <see cref="ArtifactRefusal"/> rather than silently dropping the write.
    /// </summary>
    private DetachedCreateReturnPlan? PlanDetachedCreateReturn(Entity entity, BehaviorAction action) {
        var definitions = entity.Actions
            .Concat(entity.Stages.SelectMany(stage => stage.Actions))
            .Where(candidate => string.Equals(candidate.Name, action.Name, StringComparison.Ordinal))
            .ToList();
        var hasDetachedCreate = false;
        foreach (var definition in definitions) {
            var creates = new List<CreateEntityInstance>();
            CollectDetachedCreates(definition.Effects, creates);
            if (creates.Count > 0) {
                hasDetachedCreate = true;
                break;
            }
        }
        if (!hasDetachedCreate)
            return null;

        // A group whose variants are all void has no returned root; leave its existing lowering
        // and handler behavior untouched.
        if (action.IsVoid || action.ResultTypeName is null)
            return null;

        var reportedDefinition = definitions.First(definition =>
            definition.Result.Members.Count > 0
            && string.Equals(definition.Result.Members[0].Type.TypeName, action.ResultTypeName, StringComparison.Ordinal));
        var createdEntity = _domain.Types.OfType<Entity>()
            .FirstOrDefault(candidate => string.Equals(candidate.Name, action.ResultTypeName, StringComparison.Ordinal));
        if (createdEntity is null) {
            RefuseDetachedCreateAction(entity, reportedDefinition, action.Name,
                $"the returned type '{action.ResultTypeName}' is not an entity");
            return null;
        }
        if (!_storageLookup.TryGetValue(createdEntity.Name, out var createdStore) || !createdStore.IsRoot) {
            RefuseDetachedCreateAction(entity, reportedDefinition, action.Name,
                $"the created entity '{createdEntity.Name}' is not an aggregate root the handler can add directly");
            return null;
        }

        var hasVoidVariants = false;
        foreach (var definition in definitions) {
            if (definition.Result.Members.Count == 0) {
                var voidCreates = new List<CreateEntityInstance>();
                CollectDetachedCreates(definition.Effects, voidCreates);
                if (voidCreates.Count > 0) {
                    RefuseDetachedCreateAction(entity, definition, action.Name,
                        "a void action definition with the same name creates a detached entity that the handler cannot persist");
                    return null;
                }
                hasVoidVariants = true;
                continue;
            }
            if (!string.Equals(definition.Result.Members[0].Type.TypeName, action.ResultTypeName, StringComparison.Ordinal)) {
                RefuseDetachedCreateAction(entity, definition, action.Name,
                    "an action definition with the same name does not return the same created entity type");
                return null;
            }
            var definitionCreates = new List<CreateEntityInstance>();
            CollectDetachedCreates(definition.Effects, definitionCreates);
            if (definitionCreates.Count == 0) {
                RefuseDetachedCreateAction(entity, definition, action.Name,
                    "another action definition with the same name does not create the returned entity with 'create'");
                return null;
            }
            var producers = new HashSet<CreateEntityInstance>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
            if (!TryCollectDetachedProducers(definition.Effects, action.ResultTypeName, producers)
                || producers.Count == 0) {
                RefuseDetachedCreateAction(entity, definition, action.Name,
                    $"the final statement does not return a newly created '{action.ResultTypeName}'");
                return null;
            }
            var allCreates = new HashSet<CreateEntityInstance>(definitionCreates, System.Collections.Generic.ReferenceEqualityComparer.Instance);
            if (!allCreates.SetEquals(producers)) {
                RefuseDetachedCreateAction(entity, definition, action.Name,
                    "it also creates a detached entity that the handler cannot persist, or mixes detached and attached creation");
                return null;
            }
        }
        return new DetachedCreateReturnPlan(createdEntity, hasVoidVariants);
    }

    /// <summary>
    /// The action variant whose signature the generated handler uses. Same-named stage variants
    /// lower to one merged method that is typed when any variant returns a value, so pick a typed
    /// variant when one exists rather than letting declaration order decide the handler signature.
    /// </summary>
    private static BehaviorAction RepresentativeAction(IEnumerable<BehaviorAction> actions) {
        var list = actions as IReadOnlyList<BehaviorAction> ?? actions.ToList();
        return list.FirstOrDefault(action => !action.IsVoid && action.ResultTypeName is not null)
            ?? list[0];
    }

    private sealed record DetachedCreateReturnPlan(Entity CreatedEntity, bool HasVoidVariants);

    private static void CollectDetachedCreates(IEnumerable<Effect> effects, List<CreateEntityInstance> into) {
        foreach (var effect in effects) {
            switch (effect) {
                case CreateEntityInstance create when create.RelationshipName is null:
                    into.Add(create);
                    break;
                case CompositeEffect composite:
                    CollectDetachedCreates(composite.Effects, into);
                    break;
                case ConditionalEffect conditional:
                    CollectDetachedCreates(conditional.ThenEffects, into);
                    if (conditional.ElseEffects is { Count: > 0 } otherwise)
                        CollectDetachedCreates(otherwise, into);
                    break;
                case ForEachEffect forEach:
                    CollectDetachedCreates(forEach.Body, into);
                    break;
            }
        }
    }

    private static bool TryCollectDetachedProducers(
        IReadOnlyList<Effect> effects, string expectedType, HashSet<CreateEntityInstance> producers) {
        if (effects.Count == 0)
            return false;
        return TryCollectDetachedProducer(effects[^1], expectedType, producers);
    }

    private static bool TryCollectDetachedProducer(
        Effect effect, string expectedType, HashSet<CreateEntityInstance> producers) {
        switch (effect) {
            case CreateEntityInstance create
                when create.RelationshipName is null
                    && string.Equals(create.Type.TypeName, expectedType, StringComparison.Ordinal):
                producers.Add(create);
                return true;
            case CompositeEffect composite:
                return TryCollectDetachedProducers(composite.Effects, expectedType, producers);
            case ConditionalEffect conditional when conditional.ElseEffects is { Count: > 0 }:
                return TryCollectDetachedProducers(conditional.ThenEffects, expectedType, producers)
                    && TryCollectDetachedProducers(conditional.ElseEffects, expectedType, producers);
            default:
                return false;
        }
    }

    private void RefuseDetachedCreateAction(
        Entity entity, Poly.DomainModeling.Ontology.Action definition, string actionName, string reason) {
        Refusal = new ArtifactRefusal(
            $"Action '{entity.Name}.{actionName}' creates a detached entity that the generated handler cannot persist soundly: "
            + reason + ".",
            DomainElementPath.Resolve(_domain, definition),
            definition.Location ?? entity.Location ?? _domain.Location);
    }

    private Node CreatedEntityKeyExpression(Entity createdEntity, Node valueExpr) {
        var store = GetStorageEntity(createdEntity);
        var key = RouteKeyFor(store);
        if (key.Property is { } property)
            return new Member(valueExpr, property.Name);
        // A shadow key has no CLR property to read before save: EF.Property is only valid inside a
        // LINQ query. Match the Create handler, which attributes the save to the created entity itself.
        return valueExpr;
    }

    private bool ActionNeedsRootBump(Entity entity, BehaviorAction action) {
        if (action.StageName is not null)
            return true;
        var definitions = entity.Actions
            .Concat(entity.Stages.SelectMany(stage => stage.Actions))
            .Where(candidate => string.Equals(candidate.Name, action.Name, StringComparison.Ordinal))
            .ToList();
        if (definitions.Count == 0)
            return false;
        var mutable = MutableProperties(entity);
        var guarded = GuardedCollections(entity);
        foreach (var definition in definitions) {
            foreach (var policy in definition.Policies)
                if (ExpressionReadsMutable(entity, policy.Expression, mutable, new HashSet<string>(StringComparer.Ordinal)))
                    return true;
            if (EffectsReadMutable(entity, definition.Effects, mutable)
                || CreatesIntoGuardedCollection(definition.Effects, guarded))
                return true;
        }
        return false;
    }

    private static HashSet<string> MutableProperties(Entity entity) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Walk(IEnumerable<Effect> effects) {
            foreach (var effect in effects) {
                switch (effect) {
                    case AssignEffect { Target: PropertyAccess property }:
                        names.Add(property.Name);
                        break;
                    case CompositeEffect composite:
                        Walk(composite.Effects);
                        break;
                    case ConditionalEffect conditional:
                        Walk(conditional.ThenEffects);
                        if (conditional.ElseEffects is { Count: > 0 } otherwise)
                            Walk(otherwise);
                        break;
                    case ForEachEffect forEach:
                        Walk(forEach.Body);
                        break;
                }
            }
        }
        foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions)))
            Walk(action.Effects);
        foreach (var stage in entity.Stages) {
            Walk(stage.OnEntryEffects);
            Walk(stage.OnExitEffects);
            foreach (var subscription in stage.Subscriptions)
                Walk(subscription.Effects);
        }
        foreach (var subscription in entity.Subscriptions)
            Walk(subscription.Effects);
        return names;
    }

    private static bool EffectsReadMutable(Entity entity, IEnumerable<Effect> effects, HashSet<string> mutable) {
        foreach (var effect in effects) {
            switch (effect) {
                case AssignEffect assign:
                    if (ExpressionReadsMutable(entity, assign.Value, mutable, new HashSet<string>(StringComparer.Ordinal)))
                        return true;
                    break;
                case CompositeEffect composite:
                    if (EffectsReadMutable(entity, composite.Effects, mutable))
                        return true;
                    break;
                case ConditionalEffect conditional:
                    if (ExpressionReadsMutable(entity, conditional.Condition, mutable, new HashSet<string>(StringComparer.Ordinal))
                        || EffectsReadMutable(entity, conditional.ThenEffects, mutable)
                        || (conditional.ElseEffects is { Count: > 0 } otherwise
                            && EffectsReadMutable(entity, otherwise, mutable)))
                        return true;
                    break;
                case ForEachEffect:
                case ForEachInvokeEffect:
                    return true;
                case CreateEntityInstance create when create.Initializers.Any(binding =>
                    ExpressionReadsMutable(entity, binding.Expression, mutable, new HashSet<string>(StringComparer.Ordinal))):
                    return true;
                case CreateEntityInRelationshipEffect createIn when createIn.Initializers.Any(binding =>
                    ExpressionReadsMutable(entity, binding.Expression, mutable, new HashSet<string>(StringComparer.Ordinal))):
                    return true;
                case InvokeActionEffect invoke when invoke.ParameterBindings.Any(binding =>
                    ExpressionReadsMutable(entity, binding.Expression, mutable, new HashSet<string>(StringComparer.Ordinal))):
                    return true;
            }
        }
        return false;
    }

    private static bool ExpressionReadsMutable(
        Entity scope, DomainExpression expression, HashSet<string> mutable, HashSet<string> visiting) {
        switch (expression) {
            case AnyExpr or AllExpr or NoneExpr or CountExpr or SumExpr or Exists or NotExists:
                return true;
            case RelationshipNavigation:
                return false;
            case PropertyAccess property: {
                    if (mutable.Contains(property.Name))
                        return true;
                    if (scope.Navigations.Any(nav => string.Equals(nav.Name, property.Name, StringComparison.Ordinal)
                        && nav.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany))
                        return true;
                    var policy = scope.Policies
                        .Concat(scope.Stages.SelectMany(stage => stage.Policies))
                        .FirstOrDefault(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
                    if (policy is not null
                        && visiting.Add(scope.Name + "." + policy.Name)
                        && ExpressionReadsMutable(scope, policy.Expression, mutable, visiting))
                        return true;
                    return false;
                }
            default:
                return expression.Children.OfType<DomainExpression>()
                    .Any(child => ExpressionReadsMutable(scope, child, mutable, visiting));
        }
    }

    private static HashSet<string> GuardedCollections(Entity entity) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Add(DomainExpression expression) {
            switch (expression) {
                case AnyExpr any:
                    names.Add(any.RelationshipName);
                    Add(any.Body);
                    return;
                case AllExpr all:
                    names.Add(all.RelationshipName);
                    Add(all.Body);
                    return;
                case NoneExpr none:
                    names.Add(none.RelationshipName);
                    Add(none.Body);
                    return;
                case CountExpr count:
                    names.Add(count.RelationshipName);
                    if (count.Body is not null)
                        Add(count.Body);
                    return;
                case SumExpr sum:
                    names.Add(sum.RelationshipName);
                    return;
                case RelationshipNavigation navigation:
                    names.Add(navigation.RelationshipName);
                    Add(navigation.TargetProperty);
                    return;
                default:
                    foreach (var child in expression.Children.OfType<DomainExpression>())
                        Add(child);
                    return;
            }
        }
        void AddEffects(IEnumerable<Effect> effects) {
            foreach (var effect in effects) {
                switch (effect) {
                    case CompositeEffect composite:
                        AddEffects(composite.Effects);
                        break;
                    case ConditionalEffect conditional:
                        Add(conditional.Condition);
                        AddEffects(conditional.ThenEffects);
                        if (conditional.ElseEffects is { Count: > 0 } otherwise)
                            AddEffects(otherwise);
                        break;
                    case ForEachEffect forEach:
                        if (forEach.Where is not null)
                            Add(forEach.Where);
                        AddEffects(forEach.Body);
                        break;
                }
            }
        }
        foreach (var policy in entity.Policies)
            Add(policy.Expression);
        foreach (var action in entity.Actions) {
            foreach (var policy in action.Policies)
                Add(policy.Expression);
            AddEffects(action.Effects);
        }
        foreach (var stage in entity.Stages) {
            foreach (var policy in stage.Policies)
                Add(policy.Expression);
            AddEffects(stage.OnEntryEffects);
            AddEffects(stage.OnExitEffects);
            foreach (var action in stage.Actions) {
                foreach (var policy in action.Policies)
                    Add(policy.Expression);
                AddEffects(action.Effects);
            }
        }
        return names;
    }

    private static bool CreatesIntoGuardedCollection(IEnumerable<Effect> effects, HashSet<string> guarded) {
        foreach (var effect in effects) {
            switch (effect) {
                case CreateEntityInRelationshipEffect createIn when guarded.Contains(createIn.RelationshipName):
                    return true;
                case CompositeEffect composite when CreatesIntoGuardedCollection(composite.Effects, guarded):
                    return true;
                case ConditionalEffect conditional when CreatesIntoGuardedCollection(conditional.ThenEffects, guarded)
                    || (conditional.ElseEffects is { Count: > 0 } otherwise
                        && CreatesIntoGuardedCollection(otherwise, guarded)):
                    return true;
                case ForEachEffect forEach when CreatesIntoGuardedCollection(forEach.Body, guarded):
                    return true;
            }
        }
        return false;
    }

    private MethodDefinitionNode BuildPolicyQueryMethod(Entity entity, string policyName) {
        var store = GetStorageEntity(entity);
        var key = RouteKeyFor(store);
        var parameters = new List<Parameter> {
            new(key.Name, ClrTypeNode(key.ClrType)),
            CancellationTokenParameter(),
        };
        var ct = new Variable("ct");
        var keyParam = new Variable(key.Name);
        var resultType = new NamedTypeReference("DomainResult", "Poly.Runtime",
            TypeArguments: [TypeReference.To(typeof(bool))]);
        var missing = new Invoke(new Member(resultType, "Failure"),
            FailureReturnExpression("MissingTarget",
                new Constant($"{entity.Name} not found."),
                new Constant($"{entity.Name}.{key.Name}")));
        var policy = entity.Policies
            .Concat(entity.Stages.SelectMany(stage => stage.Policies))
            .FirstOrDefault(candidate => string.Equals(candidate.Name, policyName, StringComparison.Ordinal));

        var nodes = new List<Node>();
        var locals = new List<Node>();
        var x = new Variable("x");
        var predicate = policy is null ? null : TryTranslatePolicyPredicate(entity, x, policy.Expression);
        if (predicate is not null) {
            _handlersNeedLinq = true;
            // One no-tracking scalar query answers both existence and the policy value: null means no
            // aggregate (MissingTarget), true/false its SQL-evaluated value. No tracked graph is loaded.
            Node query = new Invoke(new Member(DbMember(Pluralizer.Pluralize(entity.Name)), "AsNoTracking"));
            query = new Invoke(new Member(query, "Where"),
                new Lambda([new Parameter("x")], RouteKeyPredicate(entity, store, key, x, keyParam)));
            query = new Invoke(new Member(query, "Select"),
                new Lambda([new Parameter("x")],
                    new TypeCast(predicate, new OptionalTypeReference(TypeReference.To(typeof(bool))))));
            var value = new Variable("value");
            locals.Add(value);
            nodes.Add(new Assignment(value, ConfiguredAwait(new Invoke(
                new Member(query, "SingleOrDefaultAsync"),
                ct))));
            nodes.Add(new IfStatement(
                new Equal(value, new Constant(null!)),
                new Block([new Return(missing)])));
            nodes.Add(new Return(new Invoke(new Member(resultType, "Success"),
                new Member(value, "Value"))));
        }
        else {
            var reads = ReadsOfPolicy(entity, policyName);
            var thisReads = reads.Roots.FirstOrDefault(root => root.Name == "this")?.Children ?? [];
            var entityVar = new Variable("entity");
            var query = BuildLoadedQuery(DbMember(Pluralizer.Pluralize(entity.Name)), entity.Name, thisReads,
                noTracking: true);
            var load = new Await(new Invoke(
                new Member(new Invoke(
                    new Member(query, "SingleOrDefaultAsync"),
                    new Lambda([new Parameter("x")],
                        RouteKeyPredicate(entity, store, key, new Variable("x"), keyParam)),
                    ct), "ConfigureAwait"),
                new Constant(false)));
            nodes.Add(new Assignment(entityVar, load));
            nodes.Add(new IfStatement(
                new Equal(entityVar, new Constant(null!)),
                new Block([new Return(missing)])));
            nodes.Add(new Return(new Invoke(new Member(resultType, "Success"),
                new Invoke(new Member(entityVar, policyName)))));
            locals.Add(entityVar);
        }

        return new MethodDefinitionNode(
            $"{DomainTypeMapping.ToPascalCase(policyName)}Async",
            new NamedTypeReference(TaskTypeName, TypeArguments: [resultType]),
            parameters,
            new Block(nodes, locals),
            IsAsync: true);
    }

    private Node HandlerParameterType(string domainTypeName) {
        if (_enumLookup.ContainsKey(domainTypeName)
            || _domain.Types.OfType<Entity>().Any(e => string.Equals(e.Name, domainTypeName, StringComparison.Ordinal))
            || _domain.Types.OfType<Poly.DomainModeling.Ontology.ValueType>().Any(t => string.Equals(t.Name, domainTypeName, StringComparison.Ordinal)))
            return new NamedTypeReference(domainTypeName);
        return ClrTypeNode(GetClrTypeName(domainTypeName));
    }

    private Node RouteKeyPredicate(Entity entity, StorageEntity store, RouteKey key, Node row, Node keyValue) {
        if (key.Property is { } property)
            return new Equal(new Member(row, property.Name), keyValue);
        var shadow = DbContextGenerator.ShadowKeyName(entity, store);
        var propertyCall = new Invoke(
            new Member(new NamedTypeReference("Microsoft.EntityFrameworkCore.EF"), "Property"),
            row,
            new Constant(shadow)) {
            TypeArguments = [ClrTypeNode(key.ClrType)],
        };
        return new Equal(propertyCall, keyValue);
    }

    private List<Node>? TryBuildActionInvokeArguments(
        Entity entity, BehaviorAction action, IReadOnlyList<Parameter> actionParameters,
        IReadOnlyDictionary<string, ContractDependency> dependencies) {
        var authored = new Dictionary<string, Node>(StringComparer.Ordinal);
        for (var i = 0; i < action.Parameters.Count && i < actionParameters.Count; i++)
            authored[action.Parameters[i].Name] = new Variable(actionParameters[i].Name);
        return TryBuildActionInvokeArguments(entity, action, authored, dependencies);
    }

    private List<Node>? TryBuildActionInvokeArguments(
        Entity entity, BehaviorAction action, IReadOnlyDictionary<string, Node> authored,
        IReadOnlyDictionary<string, ContractDependency> dependencies) {
        var module = ModuleMethod(entity, action.Name);
        if (module?.Parameters is not { Count: > 0 } parameters)
            return [.. action.Parameters.Select(parameter =>
                authored.TryGetValue(parameter.Name, out var argument) ? argument : DefaultArgument())];
        var arguments = new List<Node>(parameters.Count);
        foreach (var parameter in parameters) {
            if (authored.TryGetValue(parameter.Name, out var argument)) {
                arguments.Add(argument);
                continue;
            }
            if (string.Equals(parameter.Name, "db", StringComparison.Ordinal)
                || IsStoragePortType(parameter.TypeReference)) {
                arguments.Add(Db);
                continue;
            }
            if (ContractInterfaceName(parameter.TypeReference) is { } interfaceName
                && IsContractInterface(interfaceName)
                && dependencies.TryGetValue(interfaceName, out var dependency)) {
                arguments.Add(new Variable(dependency.FieldName));
                continue;
            }
            RefuseUnsupportedHandlerParameter(entity, action.Name, parameter.Name);
            return null;
        }
        return arguments;
    }

    private sealed record EntityRefHandlerParameter(
        BehaviorParameter Parameter, Entity Target, StorageEntity Store, RouteKey Key, string KeyParameterName, bool IsRequired);

    private Node BuildEntityRefLoad(EntityRefHandlerParameter entityRef, Entity entity, BehaviorAction action, ActionReads reads) {
        var parameterReads = reads.Roots.FirstOrDefault(root =>
            string.Equals(root.Name, entityRef.Parameter.Name, StringComparison.Ordinal))?.Children ?? [];
        var query = BuildLoadedQuery(DbMember(Pluralizer.Pluralize(entityRef.Target.Name)), entityRef.Target.Name,
            parameterReads, noTracking: IsReadOnlyBehaviorAction(entity, action));
        var predicate = RouteKeyPredicate(
            entityRef.Target, entityRef.Store, entityRef.Key, new Variable("x"), new Variable(entityRef.KeyParameterName));
        return ConfiguredAwait(new Invoke(
            new Member(query, "SingleOrDefaultAsync"),
            new Lambda([new Parameter("x")], predicate),
            new Variable("ct")));
    }

    private sealed record ContractDependency(string InterfaceName, string ParameterName, string FieldName);

    private IReadOnlyDictionary<string, ContractDependency> ContractDependenciesOf(Entity entity, IReadOnlyList<BehaviorAction> actions) {
        var result = new Dictionary<string, ContractDependency>(StringComparer.Ordinal);
        var usedNames = new HashSet<string>(StringComparer.Ordinal) { "db", "_db" };
        void Add(string actionName, IReadOnlyList<BehaviorParameter> actionParameters) {
            var module = ModuleMethod(entity, actionName);
            if (module?.Parameters is not { Count: > 0 } parameters)
                return;
            var authored = actionParameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var parameter in parameters) {
                if (authored.Contains(parameter.Name)
                    || string.Equals(parameter.Name, "db", StringComparison.Ordinal)
                    || IsStoragePortType(parameter.TypeReference))
                    continue;
                if (ContractInterfaceName(parameter.TypeReference) is not { } interfaceName
                    || !IsContractInterface(interfaceName)) {
                    RefuseUnsupportedHandlerParameter(entity, actionName, parameter.Name);
                    continue;
                }
                if (result.ContainsKey(interfaceName))
                    continue;
                var parameterName = parameter.Name;
                var suffix = 2;
                while (!usedNames.Add(parameterName))
                    parameterName = parameter.Name + suffix++;
                result[interfaceName] = new ContractDependency(interfaceName, parameterName, "_" + parameterName);
            }
        }
        foreach (var action in actions)
            Add(action.Name, action.Parameters);
        return result;
    }

    private static string? ContractInterfaceName(Node? type) => type switch {
        OptionalTypeReference optional => ContractInterfaceName(optional.InnerType),
        NamedTypeReference named => named.TypeName,
        TypeReference reference => reference.TypeName,
        _ => null,
    };

    private bool IsContractInterface(string name) =>
        _domain.ImportedContracts.Any(contract =>
            string.Equals($"I{contract.Name}Operations", name, StringComparison.Ordinal))
        || _domain.ContractEvents.Any(declaration =>
            string.Equals($"I{declaration.Name}Handler", name, StringComparison.Ordinal));

    private void RefuseUnsupportedHandlerParameter(Entity entity, string actionName, string parameterName) {
        var action = entity.Actions
            .Concat(entity.Stages.SelectMany(stage => stage.Actions))
            .FirstOrDefault(candidate => string.Equals(candidate.Name, actionName, StringComparison.Ordinal));
        Refusal = new ArtifactRefusal(
            $"Action '{entity.Name}.{actionName}' has contributed parameter '{parameterName}' that the generated handler cannot supply; "
            + "only authored parameters, IStoragePort/db and contract handler/operation interfaces are supported.",
            action is not null ? DomainElementPath.Resolve(_domain, action) : DomainElementPath.Resolve(_domain, entity),
            action?.Location ?? entity.Location ?? _domain.Location);
    }

    private static bool IsStoragePortType(Node? type) => type switch {
        NamedTypeReference { TypeName: "IStoragePort" or "Poly.Runtime.IStoragePort" } => true,
        TypeReference { TypeName: "IStoragePort" or "Poly.Runtime.IStoragePort" } => true,
        OptionalTypeReference optional => IsStoragePortType(optional.InnerType),
        _ => false,
    };

    private sealed class LoadedIncludeNode(string navigation, bool isCollection, string targetEntity) {
        public string Navigation { get; } = navigation;
        public bool IsCollection { get; } = isCollection;
        public string TargetEntity { get; } = targetEntity;
        public List<LoadedIncludeNode> Children { get; } = [];
    }

    private static StorageNavigation? FindStorageNavigation(StorageEntity? store, string navigation) {
        if (store is null)
            return null;
        return store.CollectionNavigations.Concat(store.ReferenceNavigations)
            .FirstOrDefault(candidate => string.Equals(candidate.PropertyName, navigation, StringComparison.Ordinal));
    }

    /// <summary>
    /// Builds the navigation tree a query loads, merging duplicate branches and dropping EF's
    /// illegal back-walks: a reference navigation whose inverse is the edge that reached the current
    /// entity, and any navigation inverse to a collection edge. Walking those paths makes EF log
    /// <c>NavigationBaseIncludeIgnored</c> (which EF Core 11 turns into an exception) and passes the
    /// inverse graph to the reducer; the remaining navigation is populated by relationship fix-up.
    /// </summary>
    private LoadedIncludeNode BuildLoadedIncludePlan(string rootEntity, IReadOnlyList<ReadNode> reads,
        out bool hasCollectionInversePair) {
        var root = new LoadedIncludeNode("", false, rootEntity);
        var hasInversePair = false;
        void Add(LoadedIncludeNode parent, string entityName, IReadOnlyList<ReadNode> nodes,
            StorageNavigation? incoming) {
            _storageLookup.TryGetValue(entityName, out var store);
            foreach (var read in nodes) {
                var navigation = FindStorageNavigation(store, read.Navigation);
                var isInverse = incoming?.InversePropertyName is { } back
                    && string.Equals(read.Navigation, back, StringComparison.Ordinal);
                if (isInverse && (!read.IsCollection || incoming!.IsCollection))
                    continue;
                // A reference edge to a collection inverse is valid on a tracked query, but EF's
                // no-tracking include validation rejects any inverse pair. Callers keep such queries
                // tracked so the loads stay complete instead of dropping the collection.
                if (isInverse)
                    hasInversePair = true;
                var child = parent.Children.FirstOrDefault(candidate =>
                    string.Equals(candidate.Navigation, read.Navigation, StringComparison.Ordinal));
                if (child is null) {
                    child = new LoadedIncludeNode(read.Navigation, read.IsCollection, read.TargetEntity);
                    parent.Children.Add(child);
                }
                Add(child, read.TargetEntity, read.Children, navigation);
            }
        }
        Add(root, rootEntity, reads, incoming: null);
        hasCollectionInversePair = hasInversePair;
        return root;
    }

    private Node BuildLoadedQuery(
        Node source,
        string rootEntity,
        IReadOnlyList<ReadNode> reads,
        IReadOnlyList<GuardCollectionInclude>? guardIncludes = null,
        bool noTracking = false) {
        var plan = BuildLoadedIncludePlan(rootEntity, reads, out var hasInversePair);
        var paths = new List<List<LoadedIncludeNode>>();
        void Collect(LoadedIncludeNode node, List<LoadedIncludeNode> path) {
            foreach (var child in node.Children) {
                path.Add(child);
                if (child.Children.Count == 0)
                    paths.Add([.. path]);
                else
                    Collect(child, path);
                path.RemoveAt(path.Count - 1);
            }
        }
        Collect(plan, []);
        if (paths.Count == 0 && (guardIncludes is null || guardIncludes.Count == 0)) {
            return noTracking && !hasInversePair
                ? new Invoke(new Member(source, "AsNoTracking"))
                : source;
        }
        var collectionBranches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths) {
            for (var i = 0; i < path.Count; i++) {
                if (path[i].IsCollection)
                    collectionBranches.Add(i + ":" + string.Join('/', path.Take(i + 1).Select(step => step.Navigation)));
            }
        }
        var query = source;
        foreach (var path in paths) {
            Node current = query;
            for (var i = 0; i < path.Count; i++) {
                var lambdaParam = new Parameter("x");
                Node receiver = new Variable("x");
                if (i > 0 && !path[i - 1].IsCollection)
                    receiver = new NullForgiving(receiver);
                var body = new Member(receiver, path[i].Navigation);
                var lambda = new Lambda([lambdaParam], body);
                current = new Invoke(
                    new Member(current, i == 0 ? "Include" : "ThenInclude"),
                    lambda);
            }
            query = current;
        }
        foreach (var include in guardIncludes ?? []) {
            collectionBranches.Add("0:" + include.Navigation);
            var lambdaParam = new Parameter("x");
            Node body = new Member(new Variable("x"), include.Navigation);
            if (include.Predicate is not null) {
                var predicate = new Lambda([include.Item], include.Predicate);
                body = new Invoke(new Member(body, "Where"), predicate);
            }
            if (include.TakeBound is not null)
                body = new Invoke(new Member(body, "Take"), include.TakeBound);
            query = new Invoke(
                new Member(query, "Include"),
                new Lambda([lambdaParam], body));
        }
        if (collectionBranches.Count >= 2)
            query = new Invoke(new Member(query, "AsSplitQuery"));
        if (noTracking && !hasInversePair)
            query = new Invoke(new Member(query, "AsNoTracking"));
        return query;
    }

    private static Node FailureReturnExpression(string kind, Node message, Node? elementPath = null) =>
        new Invoke(
            new Member(new NamedTypeReference("DomainFailure", "Poly.Runtime"), kind),
            elementPath is null ? [message] : [message, elementPath]);

    private static Node FailureReturn(Node returnType, string kind, Node message, Node? elementPath = null) =>
        new Return(new Invoke(new Member(returnType, "Failure"),
            FailureReturnExpression(kind, message, elementPath)));

    private sealed record UniqueColumnCandidate(
        string Entity, string Column, string Table, string DbColumn, string Violation);

    private sealed record UniqueIndexCandidate(
        string[] Patterns, string[] KeyColumns, string ElementPath, string Violation);

    private IReadOnlyList<UniqueColumnCandidate> AllUniqueColumns() {
        var result = new List<UniqueColumnCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in _entities) {
            if (!_storageLookup.TryGetValue(entity.Name, out var store))
                continue;
            foreach (var column in store.Columns.Where(column => column.IsUnique)) {
                if (!seen.Add(entity.Name + "." + column.Name))
                    continue;
                result.Add(new UniqueColumnCandidate(
                    entity.Name, column.Name, store.TableName, column.ColumnName,
                    UniqueConstraintCompiler.Violation(entity.Name, column.Name)));
            }
            // A single-column declared key is a unique constraint too. If its column is already
            // unique it has a metadata entry above; never add a duplicate.
            if (store.KeyIndex is { Columns.Count: 1 } singleKey) {
                var column = singleKey.Columns[0];
                if (!column.IsUnique && seen.Add(entity.Name + "." + column.Name))
                    result.Add(new UniqueColumnCandidate(
                        entity.Name, column.Name, store.TableName, column.ColumnName,
                        UniqueConstraintCompiler.Violation(entity.Name, column.Name)));
            }
        }
        return result;
    }

    private IReadOnlyList<UniqueIndexCandidate> AllUniqueIndexes() {
        var result = new List<UniqueIndexCandidate>();
        UniqueIndexCandidate Candidate(
            string entityName, string table, IEnumerable<string> properties, IEnumerable<string> columns,
            IEnumerable<string> violationColumns) {
            var propertyList = properties.ToList();
            var columnList = columns.ToList();
            var dbNames = string.Join("_", columnList);
            var clrNames = string.Join("_", propertyList);
            var patterns = new[] {
                "IX_" + table + "_" + dbNames,
                "IX_" + table + "_" + clrNames,
                table + "_" + dbNames,
                table + "_" + clrNames,
                "UQ_" + table + "_" + dbNames,
                "UX_" + table + "_" + dbNames,
                "AK_" + table + "_" + dbNames,
                "AK_" + table + "_" + clrNames,
            }.Distinct(StringComparer.Ordinal).ToArray();
            var keyColumns = columnList.Select(column => table + "." + column).ToArray();
            return new UniqueIndexCandidate(
                patterns, keyColumns, entityName,
                UniqueConstraintCompiler.Violation(entityName, string.Join(", ", violationColumns)));
        }
        foreach (var entity in _entities) {
            if (!_storageLookup.TryGetValue(entity.Name, out var store))
                continue;
            if (store.KeyIndex is { IsUnique: true, Columns.Count: > 1 } keyIndex) {
                result.Add(Candidate(
                    entity.Name,
                    store.TableName,
                    keyIndex.Columns.Select(column => DomainTypeMapping.ToPascalCase(column.Name)),
                    keyIndex.Columns.Select(column => column.ColumnName),
                    keyIndex.Columns.Select(column => column.Name)));
            }
        }
        foreach (var scoped in _storageModel.ScopedUniqueIndexes) {
            result.Add(Candidate(
                scoped.EntityName,
                scoped.TableName,
                scoped.Properties,
                scoped.Columns,
                scoped.KeyProperties));
        }
        return result;
    }

    private string HandlerSupportName() {
        var name = $"{_domain.Name}HandlerSupport";
        var taken = _entities.Select(entity => entity.Name).ToHashSet(StringComparer.Ordinal);
        while (taken.Contains(name))
            name += "Support";
        return name;
    }

    private Node SharedSaveCall(Entity entity, Node keyExpr, Node ct) =>
        ConfiguredAwait(new Invoke(
            new Member(new NamedTypeReference(HandlerSupportName()), "SaveAsync"),
            Db, new Constant(entity.Name), keyExpr, ct));

    private TypeDefinitionNode BuildHandlerSupportType() {
        var stringType = TypeReference.To(typeof(string));
        var failureType = new OptionalTypeReference(new NamedTypeReference("DomainFailure", "Poly.Runtime"));
        var columns = AllUniqueColumns();
        var indexes = AllUniqueIndexes();
        var hasUnique = columns.Count > 0 || indexes.Count > 0;

        // Unique metadata is flattened into string arrays instead of nested record/class types: the
        // generated support stays a single class, nested types cannot leak public mutable properties,
        // and the C# reader/writer round-trips the exact shape.
        FieldDefinitionNode? uniqueColumnsField = null;
        if (columns.Count > 0) {
            var columnElements = new List<CollectionElement>();
            foreach (var column in columns) {
                columnElements.Add(new CollectionElement(new Constant(column.Table)));
                columnElements.Add(new CollectionElement(new Constant(column.DbColumn)));
                columnElements.Add(new CollectionElement(new Constant(column.Column)));
                columnElements.Add(new CollectionElement(new Constant($"{column.Entity}.{column.Column}")));
                columnElements.Add(new CollectionElement(new Constant(column.Violation)));
            }
            uniqueColumnsField = new FieldDefinitionNode(
                "UniqueColumns",
                new TypeReference("string[]"),
                DefaultValue: new CollectionExpression(columnElements),
                IsStatic: true,
                IsReadOnly: true,
                AccessModifier: Poly.Introspection.AccessModifier.Private);
        }

        FieldDefinitionNode? uniqueIndexesField = null;
        if (indexes.Count > 0) {
            var indexElements = new List<CollectionElement>();
            foreach (var index in indexes) {
                indexElements.Add(new CollectionElement(new Constant(string.Join(",", index.Patterns))));
                indexElements.Add(new CollectionElement(new Constant(string.Join(",", index.KeyColumns))));
                indexElements.Add(new CollectionElement(new Constant(index.ElementPath)));
                indexElements.Add(new CollectionElement(new Constant(index.Violation)));
            }
            uniqueIndexesField = new FieldDefinitionNode(
                "UniqueIndexes",
                new TypeReference("string[]"),
                DefaultValue: new CollectionExpression(indexElements),
                IsStatic: true,
                IsReadOnly: true,
                AccessModifier: Poly.Introspection.AccessModifier.Private);
        }

        var propertyInfoType = new NamedTypeReference("PropertyInfo", "System.Reflection");
        var intPropertiesType = new NamedTypeReference("ConcurrentDictionary", "System.Collections.Concurrent",
            TypeArguments: [stringType, propertyInfoType]);
        var intPropertiesField = new FieldDefinitionNode(
            "_intProperties",
            intPropertiesType,
            DefaultValue: new New(intPropertiesType),
            IsStatic: true,
            IsReadOnly: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);

        var methods = new List<MethodDefinitionNode> {
            BuildSharedSaveMethod(stringType, failureType, hasUnique, indexes.Count > 0),
        };
        if (_handlersNeedSharedTransaction) {
            methods.AddRange(BuildSharedTransactionMethods());
            methods.Add(BuildSharedRollbackMethod());
        }
        if (hasUnique) {
            methods.Add(BuildSharedUniqueFailureMethod(
                stringType, failureType, columns.Count > 0, indexes.Count > 0));
            methods.Add(BuildUniqueIdentifyingClauseMethod(stringType));
            if (columns.Count > 0)
                methods.Add(BuildMatchesUniqueColumnMethod(stringType));
            if (indexes.Count > 0)
                methods.Add(BuildMatchesUniqueIndexMethod(stringType));
            methods.Add(BuildContainsIdentifierMethod(stringType));
            methods.Add(BuildNormalizeIdentifierTextMethod(stringType));
            methods.Add(BuildIsIdentifierCharacterMethod());
            methods.Add(BuildSharedIsUniqueViolationMethod(stringType));
            methods.Add(BuildReadIntPropertyMethod(stringType, propertyInfoType));
        }

        var fields = new List<FieldDefinitionNode>();
        if (uniqueColumnsField is not null)
            fields.Add(uniqueColumnsField);
        if (uniqueIndexesField is not null)
            fields.Add(uniqueIndexesField);
        fields.Add(intPropertiesField);
        return new TypeDefinitionNode(
            HandlerSupportName(),
            Constructors: null,
            Methods: methods,
            Fields: fields,
            AccessModifier: Poly.Introspection.AccessModifier.Internal) {
            IsStatic = true,
            BlankLineBetweenMembers = true,
        };
    }

    private IReadOnlyList<MethodDefinitionNode> BuildSharedTransactionMethods() {
        var resultType = new NamedTypeReference("DomainResult", "Poly.Runtime");
        var typedResultType = new NamedTypeReference("DomainResult", "Poly.Runtime",
            TypeArguments: [new NamedTypeReference("T")]);
        return [
            BuildSharedTransactionMethod(resultType, null),
            BuildSharedTransactionMethod(typedResultType, [new Parameter("T")]),
        ];
    }

    private MethodDefinitionNode BuildSharedTransactionMethod(Node resultType, IReadOnlyList<Parameter>? genericParameters) {
        var dbType = new NamedTypeReference("DbContext");
        var taskType = new NamedTypeReference(TaskTypeName, TypeArguments: [resultType]);
        var bodyType = new NamedTypeReference("Func", "System", TypeArguments: [taskType]);
        var parameters = new List<Parameter> {
            new("db", dbType),
            new("body", bodyType),
            new("ct", new NamedTypeReference(CancellationTokenTypeName)),
        };
        var db = new Variable("db");
        var body = new Variable("body");
        var ct = new Variable("ct");
        var ambient = new Variable("ambient");
        var callerTransaction = new Variable("callerTransaction");
        var transaction = new Variable("transaction");
        var scope = new Variable("scope");
        var result = new Variable("result");
        var workspaceScopeType = new NamedTypeReference("WorkspaceTransactionScope", "Poly.Runtime");
        var database = new Member(db, "Database");
        var currentTransaction = new Member(database, "CurrentTransaction");
        var databaseConnection = new Invoke(new Member(database, "GetDbConnection"));
        var sameConnection = new Invoke(
            new Member(new TypeReference("object"), "ReferenceEquals"),
            [databaseConnection, new Member(ambient, "Connection")]);
        var beginTransaction = ConfiguredAwait(new Invoke(new Member(database, "BeginTransactionAsync"), ct));
        var enterScope = new Invoke(new Member(workspaceScopeType, "Enter"),
            new Invoke(new Member(transaction, "GetDbTransaction")));
        var enterCallerScope = new Invoke(new Member(workspaceScopeType, "Enter"),
            new Invoke(new Member(callerTransaction, "GetDbTransaction")));
        var rollback = ConfiguredAwait(new Invoke(new Variable("RollbackSharedTransactionAsync"), transaction));
        var commit = ConfiguredAwait(new Invoke(new Member(transaction, "CommitAsync"), ct));
        var disposeScope = new Invoke(new Member(scope, "Dispose"));
        var disposeTransaction = ConfiguredAwait(new Invoke(new Member(transaction, "DisposeAsync")));
        var nodes = new List<Node> {
            new Assignment(ambient, new Member(workspaceScopeType, "CurrentTransaction")),
            new IfStatement(
                new NotEqual(ambient, new Constant(null!)),
                new Block([
                    new IfStatement(
                        new Poly.AbstractSyntax.Nodes.And(
                            new Equal(currentTransaction, new Constant(null!)),
                            sameConnection),
                        new Block([
                            new Invoke(new Member(database, "UseTransaction"), ambient),
                        ])),
                    new Return(ConfiguredAwait(new Invoke(body))),
                ])),
            new Assignment(callerTransaction, currentTransaction),
            new IfStatement(
                new NotEqual(callerTransaction, new Constant(null!)),
                new Block([
                    new UsingStatement(
                        new Assignment(new Variable("callerScope"), enterCallerScope),
                        new Block([new Return(ConfiguredAwait(new Invoke(body)))])),
                ])),
            new Assignment(transaction, beginTransaction),
            new Assignment(scope, enterScope),
            new TryCatchFinally(
                new Block([
                    new Assignment(result, ConfiguredAwait(new Invoke(body))),
                    new IfStatement(
                        new Poly.AbstractSyntax.Nodes.Not(new Member(result, "IsSuccess")),
                        new Block([
                            rollback,
                            new Return(result),
                        ])),
                    commit,
                    new Return(result),
                ], [result]),
                CatchClauses: [
                    new CatchClause(null, null, new Block([
                        rollback,
                        new ThrowStatement(new Constant(null!)) { IsRethrow = true },
                    ])),
                ],
                FinallyBlock: new Block([
                    disposeScope,
                    disposeTransaction,
                ])),
        };
        return new MethodDefinitionNode(
            "RunEventTransactionAsync",
            taskType,
            Parameters: parameters,
            Body: new Block(nodes, [ambient, callerTransaction, transaction, scope]),
            IsAsync: true,
            IsStatic: true,
            GenericParameters: genericParameters,
            AccessModifier: Poly.Introspection.AccessModifier.Internal);
    }

    private MethodDefinitionNode BuildSharedRollbackMethod() {
        var transactionType = new NamedTypeReference("IDbContextTransaction", "Microsoft.EntityFrameworkCore.Storage");
        var transaction = new Parameter("transaction", transactionType);
        var transactionVar = new Variable("transaction");
        var rollback = ConfiguredAwait(new Invoke(new Member(transactionVar, "RollbackAsync"),
            new Member(new NamedTypeReference(CancellationTokenTypeName), "None")));
        return new MethodDefinitionNode(
            "RollbackSharedTransactionAsync",
            new NamedTypeReference(TaskTypeName),
            Parameters: [transaction],
            Body: new Block([
                new TryCatchFinally(
                    new Block([rollback]),
                    CatchClauses: [new CatchClause(new NamedTypeReference("Exception", "System"), null, new Block([]))]),
            ]),
            IsAsync: true,
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
    }

    private MethodDefinitionNode BuildSharedSaveMethod(Node stringType, Node failureType, bool withUnique, bool withUniqueIndexFallback) {
        var db = new NamedTypeReference("DbContext");
        var dbVar = new Variable("db");
        var entityVar = new Variable("entity");
        var keyVar = new Variable("key");
        var exVar = new Variable("ex");
        var failureVar = new Variable("failure");
        var concurrencyReturn = new Return(new Invoke(
            new Member(new NamedTypeReference("DomainFailure", "Poly.Runtime"), "Conflict"),
            new InterpolatedString(
                ["Concurrency conflict on '", "' '", "': the row changed after this request read it, so the request was not applied; retry it."],
                [entityVar, keyVar])));
        // A failed save must not leave pending Added/Modified/Deleted entries in the context: a retry,
        // a later SaveChanges or handler reuse on the same scoped context would otherwise persist them.
        Node ClearTrackedState() =>
            new Invoke(new Member(new Member(dbVar, "ChangeTracker"), "Clear"));
        var catches = new List<CatchClause> {
            new(new NamedTypeReference("DbUpdateConcurrencyException"), null,
                new Block([ClearTrackedState(), concurrencyReturn])),
        };
        if (withUnique) {
            var fallbackMessage = new Poly.AbstractSyntax.Nodes.Add(
                new Poly.AbstractSyntax.Nodes.Add(
                    new Constant("Unique constraint violated: a unique constraint on '"), entityVar),
                new Constant("' rejected the write."));
            catches.Add(new CatchClause(
                new NamedTypeReference("DbUpdateException"),
                "ex",
                Stmts([
                    ClearTrackedState(),
                    new Assignment(failureVar, new Invoke(
                        new Variable("UniqueFailure"), exVar)),
                    new IfStatement(
                        new NotEqual(failureVar, new Constant(null!)),
                        new Block([new Return(failureVar)])),
                    // A composite unique violation that no metadata entry attributes (for example a
                    // provider whose message names no known index) must still fail closed as Unique,
                    // never crash as an unhandled update exception.
                    .. (withUniqueIndexFallback
                        ? new Node[] {
                            new IfStatement(
                                new Invoke(new Variable("IsUniqueViolation"), exVar),
                                new Block([new Return(FailureReturnExpression("Unique", fallbackMessage, entityVar))])),
                        }
                        : []),
                    new ThrowStatement(new Constant(null!)) { IsRethrow = true },
                ])));
        }
        else {
            catches.Add(new CatchClause(
                new NamedTypeReference("DbUpdateException"),
                null,
                new Block([
                    ClearTrackedState(),
                    new ThrowStatement(new Constant(null!)) { IsRethrow = true },
                ])));
        }
        // Cancellation and provider failures must also leave no pending Added/Modified/Deleted entries
        // for a later save or a reused scoped context to observe.
        catches.Add(new CatchClause(
            new NamedTypeReference("Exception", "System"),
            null,
            new Block([
                ClearTrackedState(),
                new ThrowStatement(new Constant(null!)) { IsRethrow = true },
            ])));
        var bodyNodes = new List<Node> {
            new TryCatchFinally(
                new Block([
                    new Await(new Invoke(
                        new Member(new Invoke(new Member(dbVar, "SaveChangesAsync"), new Variable("ct")), "ConfigureAwait"),
                        new Constant(false))),
                    new Return(new Constant(null!)),
                ]),
                CatchClauses: catches),
        };
        return new MethodDefinitionNode(
            "SaveAsync",
            new NamedTypeReference("Task", TypeArguments: [failureType]),
            [new Parameter("db", db),
             new Parameter("entity", stringType),
             new Parameter("key", new OptionalTypeReference(TypeReference.To(typeof(object)))),
             new Parameter("ct", new NamedTypeReference("CancellationToken"))],
            new Block(bodyNodes),
            IsAsync: true,
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Internal);
    }

    private MethodDefinitionNode BuildSharedUniqueFailureMethod(
        Node stringType, Node failureType, bool withUniqueColumns, bool withUniqueIndexes) {
        var exVar = new Variable("ex");
        var innerVar = new Variable("inner") { DeclaredType = new OptionalTypeReference(TypeReference.To(typeof(Exception))) };
        var messageVar = new Variable("message") { DeclaredType = stringType };
        var normalizedVar = new Variable("normalized") { DeclaredType = stringType };
        var nodes = new List<Node> {
            new IfStatement(
                new Poly.AbstractSyntax.Nodes.Not(new Invoke(new Variable("IsUniqueViolation"), exVar)),
                new Block([new Return(new Constant(null!))])),
            new Assignment(innerVar, new Member(exVar, "InnerException")),
            new Assignment(messageVar, new Member(new NullForgiving(innerVar), "Message")),
            new Assignment(normalizedVar, new Invoke(new Variable("UniqueIdentifyingClause"),
                new Invoke(new Variable("NormalizeIdentifierText"), messageVar))),
        };
        if (withUniqueIndexes) {
            var i = new Variable("i") { DeclaredType = TypeReference.To(typeof(int)) };
            Node At(int offset) => new IndexAccess(new Variable("UniqueIndexes"),
                new Poly.AbstractSyntax.Nodes.Add(new Variable("i"), new Constant(offset)));
            var indexReturn = new Return(new Invoke(
                new Member(new NamedTypeReference("DomainFailure", "Poly.Runtime"), "Unique"),
                At(3), At(2)));
            nodes.Add(new ForLoop(
                new Assignment(i, new Constant(0)),
                new LessThan(new Variable("i"), new Member(new Variable("UniqueIndexes"), "Length")),
                new Assignment(i, new Poly.AbstractSyntax.Nodes.Add(new Variable("i"), new Constant(4))),
                new Block([
                    new IfStatement(
                        new Invoke(new Variable("MatchesUniqueIndex"), normalizedVar, At(0), At(1)),
                        new Block([indexReturn])),
                ]),
                DeclaredVariables: [i]));
        }
        if (withUniqueColumns) {
            var i = new Variable("i") { DeclaredType = TypeReference.To(typeof(int)) };
            Node At(int offset) => new IndexAccess(new Variable("UniqueColumns"),
                new Poly.AbstractSyntax.Nodes.Add(new Variable("i"), new Constant(offset)));
            var columnReturn = new Return(new Invoke(
                new Member(new NamedTypeReference("DomainFailure", "Poly.Runtime"), "Unique"),
                At(4), At(3)));
            nodes.Add(new ForLoop(
                new Assignment(i, new Constant(0)),
                new LessThan(new Variable("i"), new Member(new Variable("UniqueColumns"), "Length")),
                new Assignment(i, new Poly.AbstractSyntax.Nodes.Add(new Variable("i"), new Constant(5))),
                new Block([
                    new IfStatement(
                        new Invoke(new Variable("MatchesUniqueColumn"), normalizedVar, At(0), At(1), At(2)),
                        new Block([columnReturn])),
                ]),
                DeclaredVariables: [i]));
        }
        nodes.Add(new Return(new Constant(null!)));
        return new MethodDefinitionNode(
            "UniqueFailure",
            failureType,
            [new Parameter("ex", new NamedTypeReference("DbUpdateException"))],
            new Block(nodes, [innerVar, messageVar, normalizedVar]),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
    }

    private MethodDefinitionNode BuildMatchesUniqueIndexMethod(Node stringType) {
        var normalized = new Parameter("normalized", stringType);
        var patterns = new Parameter("patterns", stringType);
        var keyColumns = new Parameter("keyColumns", stringType);
        var pattern = new Variable("pattern");
        var column = new Variable("column");
        Node Contains(Node value) => new Invoke(new Variable("ContainsIdentifier"), normalized, value);
        Node Split(Node text) => new Invoke(new Member(text, "Split"), new Constant(','));
        return new MethodDefinitionNode(
            "MatchesUniqueIndex",
            TypeReference.To(typeof(bool)),
            [normalized, patterns, keyColumns],
            new Block([
                new ForEachLoop(pattern, Split(patterns), new Block([
                    new IfStatement(
                        Contains(pattern),
                        new Block([new Return(new Constant(true))])),
                ])),
                new ForEachLoop(column, Split(keyColumns), new Block([
                    new IfStatement(
                        new Poly.AbstractSyntax.Nodes.Not(Contains(column)),
                        new Block([new Return(new Constant(false))])),
                ])),
                new Return(new Poly.AbstractSyntax.Nodes.GreaterThan(
                    new Member(keyColumns, "Length"), new Constant(0))),
            ]),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
    }

    private MethodDefinitionNode BuildUniqueIdentifyingClauseMethod(Node stringType) {
        var message = new Parameter("message", stringType);
        var clause = new Variable("clause") { DeclaredType = stringType };
        var cut = new Variable("cut") { DeclaredType = TypeReference.To(typeof(int)) };
        Node IndexOf(string marker) => new Invoke(new Member(new Variable("clause"), "IndexOf"),
            new Constant(marker),
            new Member(new NamedTypeReference("StringComparison", "System"), "OrdinalIgnoreCase"));
        Node After(int offset) => new Invoke(new Member(new Variable("clause"), "Substring"),
            new Poly.AbstractSyntax.Nodes.Add(cut, new Constant(offset)));
        List<Node> CutBefore(string marker) => [
            new Assignment(cut, IndexOf(marker)),
            new IfStatement(
                new GreaterThanOrEqual(cut, new Constant(0)),
                new Block([new Assignment(clause, new Invoke(new Member(new Variable("clause"), "Substring"),
                    new Constant(0), cut))])),
        ];
        var nodes = new List<Node> {
            new Assignment(clause, message),
        };
        nodes.AddRange(CutBefore("duplicate key value is"));
        nodes.AddRange(CutBefore("DETAIL:"));
        nodes.AddRange([
            new Assignment(cut, IndexOf(" for key ")),
            new IfStatement(
                new GreaterThanOrEqual(cut, new Constant(0)),
                new Block([new Assignment(clause, After(9))])),
        ]);
        return new MethodDefinitionNode(
            "UniqueIdentifyingClause",
            stringType,
            [message],
            new Block([.. nodes, new Return(clause)], [clause, cut]),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
    }

    private MethodDefinitionNode BuildMatchesUniqueColumnMethod(Node stringType) {
        var normalized = new Parameter("normalized", stringType);
        var table = new Parameter("table", stringType);
        var dbColumn = new Parameter("dbColumn", stringType);
        var column = new Parameter("column", stringType);
        Node Concat(params Node[] parts) {
            Node result = parts[0];
            for (var i = 1; i < parts.Length; i++)
                result = new Poly.AbstractSyntax.Nodes.Add(result, parts[i]);
            return result;
        }
        Node Contains(Node pattern) => new Invoke(new Variable("ContainsIdentifier"), new Variable("normalized"), pattern);
        Node Patterns() {
            var patterns = new[] {
                Concat(table, new Constant("."), dbColumn),
                Concat(table, new Constant("."), column),
                Concat(new Constant("IX_"), table, new Constant("_"), dbColumn),
                Concat(table, new Constant("_"), dbColumn),
                Concat(table, new Constant("_"), column),
                Concat(table, new Constant("_"), dbColumn, new Constant("_key")),
                Concat(table, new Constant("_"), column, new Constant("_key")),
                Concat(new Constant("UQ_"), table, new Constant("_"), dbColumn),
                Concat(new Constant("UX_"), table, new Constant("_"), dbColumn),
                Concat(new Constant("AK_"), table, new Constant("_"), dbColumn),
                Concat(new Constant("AK_"), table, new Constant("_"), column),
                Concat(table, new Constant("("), dbColumn, new Constant(")")),
                Concat(table, new Constant("("), column, new Constant(")")),
            };
            Node combined = Contains(patterns[0]);
            for (var i = 1; i < patterns.Length; i++)
                combined = new Poly.AbstractSyntax.Nodes.Or(combined, Contains(patterns[i]));
            return combined;
        }
        return new MethodDefinitionNode(
            "MatchesUniqueColumn",
            TypeReference.To(typeof(bool)),
            [normalized, table, dbColumn, column],
            new Block([
                new Return(Patterns()),
            ]),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
    }

    private MethodDefinitionNode BuildContainsIdentifierMethod(Node stringType) {
        var message = new Parameter("message", stringType);
        var pattern = new Parameter("pattern", stringType);
        var intType = TypeReference.To(typeof(int));
        var boolType = TypeReference.To(typeof(bool));
        var index = new Variable("index") { DeclaredType = intType };
        var before = new Variable("before") { DeclaredType = boolType };
        var afterIndex = new Variable("afterIndex") { DeclaredType = intType };
        var after = new Variable("after") { DeclaredType = boolType };
        Node IndexOf(int offset) => new Invoke(new Member(new Variable("message"), "IndexOf"),
            new Variable("pattern"), new Poly.AbstractSyntax.Nodes.Add(index, new Constant(offset)),
            new Member(new NamedTypeReference("StringComparison", "System"), "OrdinalIgnoreCase"));
        var body = new Block([
            new Assignment(index, new Invoke(new Member(new Variable("message"), "IndexOf"),
                new Variable("pattern"), new Member(new NamedTypeReference("StringComparison", "System"), "OrdinalIgnoreCase"))),
            new WhileLoop(
                new GreaterThanOrEqual(index, new Constant(0)),
                new Block([
                    new Assignment(before, new Poly.AbstractSyntax.Nodes.Or(
                        new Equal(index, new Constant(0)),
                        new Poly.AbstractSyntax.Nodes.Not(new Invoke(new Variable("IsIdentifierCharacter"),
                            new IndexAccess(message, new Poly.AbstractSyntax.Nodes.Subtract(index, new Constant(1))))))),
                    new Assignment(afterIndex, new Poly.AbstractSyntax.Nodes.Add(index, new Member(new Variable("pattern"), "Length"))),
                    new Assignment(after, new Poly.AbstractSyntax.Nodes.Or(
                        new Equal(afterIndex, new Member(new Variable("message"), "Length")),
                        new Poly.AbstractSyntax.Nodes.Not(new Invoke(new Variable("IsIdentifierCharacter"),
                            new IndexAccess(message, afterIndex))))),
                    new IfStatement(
                        new Poly.AbstractSyntax.Nodes.And(before, after),
                        new Block([new Return(new Constant(true))])),
                    new Assignment(index, IndexOf(1)),
                ], [before, afterIndex, after])),
            new Return(new Constant(false)),
        ], [index]);
        return new MethodDefinitionNode(
            "ContainsIdentifier",
            TypeReference.To(typeof(bool)),
            [message, pattern],
            body,
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
    }

    private MethodDefinitionNode BuildNormalizeIdentifierTextMethod(Node stringType) {
        var message = new Parameter("message", stringType);
        Node Replace(Node source, string from) => new Invoke(new Member(source, "Replace"), new Constant(from), new Constant(""));
        Node normalized = Replace(Replace(Replace(Replace(new Variable("message"), "\""), "["), "]"), "`");
        return new MethodDefinitionNode(
            "NormalizeIdentifierText",
            stringType,
            [message],
            new Block([new Return(normalized)]),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
    }

    private static MethodDefinitionNode BuildIsIdentifierCharacterMethod() {
        var character = new Parameter("character", TypeReference.To(typeof(char)));
        return new MethodDefinitionNode(
            "IsIdentifierCharacter",
            TypeReference.To(typeof(bool)),
            [character],
            new Block([new Return(new Poly.AbstractSyntax.Nodes.Or(
                new Invoke(new Member(new NamedTypeReference("Char", "System"), "IsLetterOrDigit"), new Variable("character")),
                new Equal(new Variable("character"), new Constant('_'))))]),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
    }

    private MethodDefinitionNode BuildSharedIsUniqueViolationMethod(Node stringType) {
        var exVar = new Variable("ex");
        var innerVar = new Variable("inner");
        var typeVar = new Variable("type");
        var nameVar = new Variable("name");
        var codeVar = new Variable("code");
        var numberVar = new Variable("number");
        Node ReadInt(Variable into) => new Assignment(into,
            new Invoke(new Variable("ReadIntProperty"), innerVar, typeVar, new Constant(
                ReferenceEquals(into, codeVar) ? "SqliteExtendedErrorCode" : "Number")));
        Node CodeCheck(Variable value, int first, int second) => new Poly.AbstractSyntax.Nodes.Or(
            new Equal(value, new Constant(first)),
            new Equal(value, new Constant(second)));
        var nodes = new List<Node> {
            new Assignment(innerVar, new Member(exVar, "InnerException")),
            new IfStatement(new Equal(innerVar, new Constant(null!)),
                new Block([new Return(new Constant(false))])),
            new Assignment(typeVar, new Invoke(new Member(innerVar, "GetType"))),
            new Assignment(nameVar, new Member(typeVar, "Name")),
            new IfStatement(new Equal(nameVar, new Constant("SqliteException")), Stmts([
                ReadInt(codeVar),
                new IfStatement(CodeCheck(codeVar, 2067, 1555), new Block([new Return(new Constant(true))])),
            ])),
            new IfStatement(new Equal(nameVar, new Constant("SqlException")), Stmts([
                ReadInt(numberVar),
                new IfStatement(CodeCheck(numberVar, 2601, 2627), new Block([new Return(new Constant(true))])),
            ])),
            new Return(new Constant(false)),
        };
        return new MethodDefinitionNode(
            "IsUniqueViolation",
            TypeReference.To(typeof(bool)),
            [new Parameter("ex", new NamedTypeReference("DbUpdateException"))],
            Stmts(nodes),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
    }

    private MethodDefinitionNode BuildReadIntPropertyMethod(Node stringType, Node propertyInfoType) {
        var inner = new Parameter("inner", TypeReference.To(typeof(Exception)));
        var type = new Parameter("type", TypeReference.To(typeof(Type)));
        var name = new Parameter("name", stringType);
        var key = new Variable("key") { DeclaredType = stringType };
        var property = new Variable("property") { DeclaredType = new OptionalTypeReference(propertyInfoType) };
        var stored = new Variable("stored") { DeclaredType = propertyInfoType };
        var value = new Variable("value") { DeclaredType = new OptionalTypeReference(TypeReference.To(typeof(object))) };
        Node DictionaryCall(string method, params Node[] args) => new Invoke(new Member(new Variable("_intProperties"), method), args);
        var nodes = new List<Node> {
            new Assignment(key, new Poly.AbstractSyntax.Nodes.Add(
                new Poly.AbstractSyntax.Nodes.Add(new Member(new Variable("type"), "FullName"), new Constant("|")),
                new Variable("name"))),
            new IfStatement(
                new Poly.AbstractSyntax.Nodes.Not(DictionaryCall("ContainsKey", key)),
                new Block([
                    new Assignment(property, new Invoke(new Member(new Variable("type"), "GetProperty"), new Variable("name"))),
                    new IfStatement(
                        new Equal(property, new Constant(null!)),
                        new Block([new Return(new Constant(null!))])),
                    new Invoke(new Member(new Variable("_intProperties"), "TryAdd"), key, property),
                ], [property])),
            new Assignment(stored, new IndexAccess(new Variable("_intProperties"), key)),
            new Assignment(value, new Invoke(new Member(new Variable("stored"), "GetValue"), new Variable("inner"))),
            new IfStatement(
                new Equal(value, new Constant(null!)),
                new Block([new Return(new Constant(null!))])),
            new Return(new Invoke(new Member(new NamedTypeReference("Convert", "System"), "ToInt32"), value)),
        };
        return new MethodDefinitionNode(
            "ReadIntProperty",
            new OptionalTypeReference(TypeReference.To(typeof(int))),
            [inner, type, name],
            new Block(nodes, [key, stored, value]),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
    }

    private bool IsActionReadOnly(Entity entity, BehaviorAction action) =>
        !ActionMutates(entity.Name, action.Name, null, new HashSet<(string Entity, string Action)>());

    private bool ActionMutates(string entityName, string actionName,
        IReadOnlyDictionary<string, string>? binders, HashSet<(string Entity, string Action)> visiting) {
        if (!visiting.Add((entityName, actionName)))
            return false;
        var entity = FindEntity(entityName);
        if (entity is null)
            return true;
        var definitions = entity.Actions
            .Concat(entity.Stages.SelectMany(stage => stage.Actions))
            .Where(candidate => string.Equals(candidate.Name, actionName, StringComparison.Ordinal))
            .ToList();
        if (definitions.Count == 0)
            return true;
        if (EntityActionContractEventWrites(entity, actionName))
            return true;
        foreach (var definition in definitions) {
            if (EffectsMutate(entity, definition.Effects, binders, visiting))
                return true;
        }
        return false;
    }

    private bool EntityActionContractEventWrites(Entity entity, string actionName) =>
        _domain.ContractEvents.Any(declaration =>
            string.Equals(declaration.EntityName, entity.Name, StringComparison.Ordinal)
            && ContractEventDeclaration.Resolve(_domain, declaration) is { Kind: ContractEventObservableKind.Action } resolved
            && resolved.Action is { } eventAction
            && string.Equals(eventAction.Name, actionName, StringComparison.Ordinal));

    private bool EffectsMutate(Entity entity, IEnumerable<Effect> effects,
        IReadOnlyDictionary<string, string>? binders, HashSet<(string Entity, string Action)> visiting) {
        foreach (var effect in effects) {
            switch (effect) {
                case AssignEffect:
                case CreateEntityInstance:
                case CreateEntityInRelationshipEffect:
                case LinkEffect:
                case UnlinkEffect:
                case StageTransitionEffect:
                    return true;
                case CompositeEffect composite:
                    if (EffectsMutate(entity, composite.Effects, binders, visiting))
                        return true;
                    break;
                case ConditionalEffect conditional:
                    if (EffectsMutate(entity, conditional.ThenEffects, binders, visiting)
                        || (conditional.ElseEffects is { Count: > 0 } otherwise
                            && EffectsMutate(entity, otherwise, binders, visiting)))
                        return true;
                    break;
                case ForEachEffect forEach:
                    var forEachTarget = RelationshipTarget(entity.Name, forEach.RelationshipName);
                    var forEachBinders = binders is null
                        ? new Dictionary<string, string>(StringComparer.Ordinal)
                        : new Dictionary<string, string>(binders, StringComparer.Ordinal);
                    if (forEachTarget is not null)
                        forEachBinders[forEach.BinderName] = forEachTarget;
                    if (EffectsMutate(entity, forEach.Body, forEachBinders, visiting))
                        return true;
                    break;
                case ForEachInvokeEffect forEachInvoke:
                    var invokeTarget = RelationshipTarget(entity.Name, forEachInvoke.RelationshipName);
                    if (invokeTarget is null
                        || ActionMutates(invokeTarget, forEachInvoke.ActionName, binders, visiting))
                        return true;
                    break;
                case InvokeActionEffect invoke:
                    string? targetName;
                    IReadOnlyDictionary<string, string>? targetBinders = binders;
                    if (invoke.TargetRelationship is null) {
                        targetName = entity.Name;
                    }
                    else if (binders is not null && binders.TryGetValue(invoke.TargetRelationship, out var bound)) {
                        targetName = bound;
                    }
                    else {
                        targetName = RelationshipTarget(entity.Name, invoke.TargetRelationship);
                    }
                    if (targetName is null
                        || ActionMutates(targetName, invoke.ActionName, targetBinders, visiting))
                        return true;
                    break;
                default:
                    return true;
            }
        }
        return false;
    }

    private IReadOnlyList<string> CreatedEntitiesOf(Entity entity, BehaviorAction action) {
        var names = new List<string>();
        foreach (var definition in entity.Actions
                     .Concat(entity.Stages.SelectMany(stage => stage.Actions))
                     .Where(candidate => string.Equals(candidate.Name, action.Name, StringComparison.Ordinal)))
            foreach (var effect in definition.Effects)
                CollectEffectCreated(effect, names);
        return names.Distinct(StringComparer.Ordinal).ToList();

        static void CollectEffectCreated(Effect effect, List<string> into) {
            switch (effect) {
                case Poly.DomainModeling.Ontology.Effects.CreateEntityInstance create:
                    into.Add(create.Type.TypeName);
                    break;
                case Poly.DomainModeling.Ontology.Effects.CreateEntityInRelationshipEffect createIn:
                    if (createIn.ResolvedTargetType is { } resolved)
                        into.Add(resolved.TypeName);
                    break;
                case Poly.DomainModeling.Ontology.Effects.CompositeEffect composite:
                    foreach (var child in composite.Effects)
                        CollectEffectCreated(child, into);
                    break;
                case Poly.DomainModeling.Ontology.Effects.ConditionalEffect conditional:
                    foreach (var child in conditional.ThenEffects)
                        CollectEffectCreated(child, into);
                    if (conditional.ElseEffects is { } otherwise)
                        foreach (var child in otherwise)
                            CollectEffectCreated(child, into);
                    break;
                case Poly.DomainModeling.Ontology.Effects.ForEachEffect forEach:
                    foreach (var child in forEach.Body)
                        CollectEffectCreated(child, into);
                    break;
            }
        }
    }
}
