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

using SN = Poly.AbstractSyntax.Nodes;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (Handlers) — per-aggregate *Actions and *Queries services with direct
// constructor-injected DbContext, explicit per-action loading, and one standard EF unit of work.
public sealed partial class MinimalApiGenerator {
    private bool _handlersNeedLinq;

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
            if (policies.Count > 0) {
                types.Add(BuildQueriesType(entity, policies, dbContextName));
                if (Refusal is not null)
                    return null;
            }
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
            var plan = ContractEventSubscriberAnalysis.Analyze(_domain, binding, entity, variants, _analysis);
            if (!plan.IsStateless && (plan.Relationship is null || plan.RelationshipError is not null)) {
                throw new InvalidOperationException(
                    $"Event binding '{binding.Name}' on domain '{_domain.Name}' does not resolve a direct relationship for stateful action '{entity.Name}.{action.Name}'; analysis must reject it before generation.");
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
        if (valueType is null || plan.Fields.Count == 0)
            return new Default(payloadType);
        var assignments = new List<WithMemberAssignment>();
        foreach (var property in valueType.Properties) {
            var field = plan.Fields.FirstOrDefault(candidate =>
                    string.Equals(candidate.SourceMemberName, property.Name, StringComparison.Ordinal))
                ?? plan.Fields.FirstOrDefault(candidate =>
                    string.Equals(candidate.DomainName, property.Name, StringComparison.Ordinal));
            if (field is null)
                continue;
            Node value = new Member(internalEvent, field.MemberName);
            if (Poly.DomainModeling.Lowering.DateTimeShapeWalker.IsDateTimeType(property.Type.TypeName))
                value = Poly.DomainModeling.Lowering.DateTimeShapeWalker.ToUtc(value);
            else if (Poly.DomainModeling.Lowering.DateTimeShapeWalker.NormalizeValue(_domain, property.Type.TypeName, value) is { } normalized)
                value = normalized;
            assignments.Add(new WithMemberAssignment(
                ContractValueShape.PropertyName(property.Name),
                value));
        }
        return assignments.Count == 0
            ? new Default(payloadType)
            : new WithExpression(new Default(payloadType), assignments);
    }

    private static Node DefaultArgument() => new NullForgiving(new Default());

    private static AttributeNode SuppressUnusedPayloadParameter() => new(
        "System.Diagnostics.CodeAnalysis.SuppressMessage(\"Style\", \"IDE0060:Remove unused parameter\", Justification = \"Generated internal event-handler signature carries the internal propagation payload.\")",
        []);

    private static AttributeNode SuppressUnreadAuthoredParameters(IReadOnlyList<string> names) => new(
        "System.Diagnostics.CodeAnalysis.SuppressMessage(\"Style\", \"IDE0060:Remove unused parameter\", Justification = "
        + $"\"Public DSL action signature preserves authored parameter(s): {string.Join(", ", names)}.\")",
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
        var isVoid = action.IsVoid || action.ResultTypeName is null;
        var returnType = isVoid
            ? new NamedTypeReference("DomainResult", "Poly.Runtime")
            : new NamedTypeReference("DomainResult", "Poly.Runtime",
                TypeArguments: [HandlerParameterType(action.ResultTypeName!)]);
        var taskType = new NamedTypeReference(TaskTypeName, TypeArguments: [returnType]);
        var takenNames = new HashSet<string>(StringComparer.Ordinal) {
            "payload", "ct", "db", "result", "entity", "entities", "failure", "x",
        };
        foreach (var parameter in action.Parameters)
            takenNames.Add(parameter.Name);
        var aggregateIdName = "aggregateId";
        for (var suffix = 2; !takenNames.Add(aggregateIdName); suffix++)
            aggregateIdName = $"aggregateId{suffix}";
        var aggregateId = new Variable(aggregateIdName);
        var parameters = new List<Parameter> {
            new("payload", InternalEventDtoType(binding)),
            new(aggregateIdName, ClrTypeNode("string")),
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
        var internalActionMethodName = InternalEventFacts.EntityActionMethodName(action.Name);
        var crossMutates = MayMutateAcrossDomain(entity.Name, internalActionMethodName);
        var sharesTransaction = DomainModuleLowering.ActionDispatchesContractEventHook(_domain, entity, action.Name)
            || crossMutates;
        // A pure scalar-assign stateful event action has no row-dependent guards, no stage transition,
        // no created/linked graph and no event hook, so the relational host can apply it as one set-based
        // UPDATE instead of loading every related row to change a flag. The statement only writes the
        // assigned columns and increments the concurrency token from the current row, so it cannot
        // overwrite a concurrent writer's columns and a stale tracked writer still loses on its token.
        if (!sharesTransaction
            && TryBuildBulkInternalEventStatefulUpdate(entity, action, subscription, store, aggregateId, out var bulkStatement)) {
            nodes.Add(new IfStatement(
                new Invoke(new Member(new Member(Db, "Database"), "IsRelational")),
                new Block([
                    bulkStatement!,
                    new Return(SuccessExpression(returnType, isVoid)),
                ])));
        }
        if (sharesTransaction)
            nodes.Add(JoinAmbientTransactionCall());
        Node query = DbMember(Pluralizer.Pluralize(entity.Name));
        var relationship = plan.Relationship
            ?? throw new InvalidOperationException(
                $"Event binding '{binding.Name}' on domain '{_domain.Name}' has no direct relationship for stateful action '{entity.Name}.{action.Name}'.");
        Node condition = new Equal(
            new Member(new Variable("x"), relationship.ConsumerPropertyName),
            aggregateId);
        query = new Invoke(new Member(query, "Where"),
            new Lambda([new Parameter("x")], condition));
        var reads = ReadsOf(entity, action);
        var thisReads = reads.Roots.FirstOrDefault(root => root.Name == "this")?.Children ?? [];
        query = BuildLoadedQuery(query, entity.Name, thisReads,
            noTracking: IsReadOnlyBehaviorAction(entity, action));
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
        nodes.Add(new IfStatement(
            new Equal(new Member(entities, "Count"), new Constant(0)),
            new Block([new Return(SuccessExpression(returnType, isVoid))])));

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
            new Assignment(resultVariable, EntityInvocation(
                entity.Name, internalActionMethodName, entityVariable, invokeArgs, new Variable("ct"))),
            new IfStatement(
                new Poly.AbstractSyntax.Nodes.Not(new Member(resultVariable, "IsSuccess")),
                new Block([new Return(resultVariable)])),
        ], [resultVariable]);
        actionNodes.Add(new ForEachLoop(entityVariable, entities, loopBody));

        if (!IsActionReadOnly(entity, action) || crossMutates) {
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
                new Member(new NamedTypeReference("PolyRuntimeStorage", "Poly.Runtime"), "RunEventTransactionAsync"),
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
            CrossDomainReadScope(new Block(nodes, locals),
                parameters.Any(parameter => ContractInterfaceName(parameter.TypeReference) is { } interfaceName
                    && CrossDomainPlan.IsAccessInterface(interfaceName))),
            IsAsync: true);
        return plan.Fields.Count == 0
            ? method with { Attributes = [SuppressUnusedPayloadParameter()] }
            : method;
    }

    private MethodDefinitionNode? BuildInternalEventStatefulSyncMethod(
        Entity entity,
        BehaviorAction action,
        EventActionSubscription subscription,
        IReadOnlyDictionary<string, ContractDependency> dependencies) {
        var definition = subscription.Definition;
        var binding = subscription.Binding;
        var plan = subscription.Plan;
        var isVoid = action.IsVoid || action.ResultTypeName is null;
        var returnType = isVoid
            ? new NamedTypeReference("DomainResult", "Poly.Runtime")
            : new NamedTypeReference("DomainResult", "Poly.Runtime",
                TypeArguments: [HandlerParameterType(action.ResultTypeName!)]);
        var takenNames = new HashSet<string>(StringComparer.Ordinal) {
            "payload", "db", "result", "entity", "entities", "failure", "x",
        };
        foreach (var parameter in action.Parameters)
            takenNames.Add(parameter.Name);
        var aggregateIdName = "aggregateId";
        for (var suffix = 2; !takenNames.Add(aggregateIdName); suffix++)
            aggregateIdName = $"aggregateId{suffix}";
        var aggregateId = new Variable(aggregateIdName);
        var parameters = new List<Parameter> {
            new("payload", InternalEventDtoType(binding)),
            new(aggregateIdName, ClrTypeNode("string")),
        };
        var locals = new List<Node>();
        var nodes = new List<Node>();
        var carriedFields = InternalEventFacts.CarriedPayloadFieldNames(plan);
        var payloadName = binding.LocalParameterName;
        var canUseAuthoredPayloadName = payloadName is not ("payload" or "db" or "result" or "entity" or "entities" or "failure" or "x");
        var publicPayload = new Variable(canUseAuthoredPayloadName ? payloadName : "__publicPayload");
        locals.Add(publicPayload);
        nodes.Add(new Assignment(publicPayload,
            BuildPublicPayloadFromInternalEvent(binding, plan, definition, new Variable("payload"))));
        if (canUseAuthoredPayloadName) {
            nodes.AddRange(ValuePayloadGuardWriter.Guards(
                entity, definition, _domain, _analysis, returnType, carriedFields));
        }

        var syncActionMethodName = InternalEventFacts.EntityActionMethodName(action.Name);
        if (IsAsyncEntityMethod(entity.Name, syncActionMethodName)) {
            var asyncFailure = new Invoke(new Member(returnType, "Failure"),
                new Invoke(new Member(new NamedTypeReference("DomainFailure", "Poly.Runtime"), "Constraint"),
                    new Constant($"Event action '{entity.Name}.{action.Name}' is asynchronous; use the async event handler."),
                    new Constant($"{entity.Name}.{action.Name}")));
            var unsupported = new MethodDefinitionNode(
                $"__Event{DomainTypeMapping.ToPascalCase(action.Name)}",
                returnType,
                parameters,
                new Block([new Return(asyncFailure)]));
            return unsupported with {
                Attributes = [
                    new AttributeNode(
                        "System.Diagnostics.CodeAnalysis.SuppressMessage(\"Style\", \"IDE0060:Remove unused parameter\", Justification = \"Generated synchronous event entry refuses an async cross-domain action; HandleAsync runs it.\")",
                        [])
                ],
            };
        }
        var store = GetStorageEntity(entity);
        var key = RouteKeyFor(store);
        var sharesTransaction = DomainModuleLowering.ActionDispatchesContractEventHook(_domain, entity, action.Name);
        if (sharesTransaction)
            nodes.Add(JoinAmbientTransactionCall());
        Node query = DbMember(Pluralizer.Pluralize(entity.Name));
        var relationship = plan.Relationship
            ?? throw new InvalidOperationException(
                $"Event binding '{binding.Name}' on domain '{_domain.Name}' has no direct relationship for stateful action '{entity.Name}.{action.Name}'.");
        Node condition = new Equal(
            new Member(new Variable("x"), relationship.ConsumerPropertyName),
            aggregateId);
        query = new Invoke(new Member(query, "Where"),
            new Lambda([new Parameter("x")], condition));
        var reads = ReadsOf(entity, action);
        var thisReads = reads.Roots.FirstOrDefault(root => root.Name == "this")?.Children ?? [];
        query = BuildLoadedQuery(query, entity.Name, thisReads,
            noTracking: IsReadOnlyBehaviorAction(entity, action));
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
        nodes.Add(new Assignment(entities, new Invoke(new Member(query, "ToList"))));
        nodes.Add(new IfStatement(
            new Equal(new Member(entities, "Count"), new Constant(0)),
            new Block([new Return(SuccessExpression(returnType, isVoid))])));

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
            actionNodes.Add(new Assignment(failure, SharedSaveCallSync(entity, new Constant(null!))));
            actionNodes.Add(new IfStatement(
                new NotEqual(failure, new Constant(null!)),
                new Block([new Return(new Invoke(new Member(returnType, "Failure"), failure))])));
        }
        actionNodes.Add(new Return(SuccessExpression(returnType, isVoid)));
        if (sharesTransaction) {
            var lambda = new Lambda([], new Block(actionNodes, actionLocals));
            var call = new Invoke(
                new Member(new NamedTypeReference("PolyRuntimeStorage", "Poly.Runtime"), "RunEventTransaction"),
                [Db, lambda]);
            if (!isVoid)
                call = call with { TypeArguments = [HandlerParameterType(action.ResultTypeName!)] };
            nodes.Add(new Return(call));
        }
        else {
            nodes.AddRange(actionNodes);
        }
        var method = new MethodDefinitionNode(
            $"__Event{DomainTypeMapping.ToPascalCase(action.Name)}",
            returnType,
            parameters,
            new Block(nodes, locals));
        return plan.Fields.Count == 0
            ? method with { Attributes = [SuppressUnusedPayloadParameter()] }
            : method;
    }

    private static Invoke JoinAmbientTransactionCall() =>
        new(new Member(new NamedTypeReference("PolyRuntimeStorage", "Poly.Runtime"), "JoinAmbientTransaction"), Db);

    private static IReadOnlyList<string> PolicyNamesOf(Entity entity) =>
        [.. entity.Policies
            .Concat(entity.Stages.SelectMany(stage => stage.Policies))
            .Where(policy => !policy.IsInlineGuard)
            .Select(policy => policy.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)];

    private sealed record BulkAssignment(string PropertyName, Node ValueNode, StorageColumn Column);

    private bool TryBuildBulkInternalEventStatefulUpdate(
        Entity entity,
        BehaviorAction action,
        EventActionSubscription subscription,
        StorageEntity store,
        Node aggregateId,
        out Node? statement) {
        statement = null;
        if (subscription.Variants.Count != 1 || action.StageName is not null)
            return false;
        var definition = subscription.Definition;
        if (definition.Policies.Count != 0
            || entity.Stages.Any(stage => stage.Policies.Count != 0)
            || !(action.IsVoid || action.ResultTypeName is null))
            return false;
        if (!TryCollectBulkAssignments(entity, store, definition.Effects, out var assignments) || assignments.Count == 0)
            return false;
        var relationship = subscription.Plan.Relationship;
        if (relationship is null)
            return false;
        var row = new Variable("x");
        Node condition = new Equal(new Member(row, relationship.ConsumerPropertyName), aggregateId);
        Node? changed = null;
        foreach (var assignment in assignments) {
            if (BulkPropertyDiffers(assignment) is not { } differs)
                return false;
            changed = changed is null ? differs : new SN.Or(changed, differs);
        }
        // SaveChanges leaves an entity untouched (and its concurrency token unchanged) when an
        // assignment writes the value it already holds. Restrict the set-based update to rows where
        // at least one assigned column actually changes, so the Version bump matches modified rows.
        if (changed is not null)
            condition = new SN.And(condition, changed);
        Node query = DbMember(Pluralizer.Pluralize(entity.Name));
        query = new Invoke(new Member(query, "Where"),
            new Lambda([new Parameter("x")], condition));
        var setCalls = new Parameter("s");
        Node chain = new Variable("s");
        foreach (var assignment in assignments) {
            var propertyRow = new Variable("x");
            Node property = new Member(propertyRow, assignment.PropertyName);
            chain = new Invoke(new Member(chain, "SetProperty"),
                new Lambda([new Parameter("x")], property),
                assignment.ValueNode);
        }
        // SaveChanges bumps every modified tracked row's shadow concurrency token from OriginalValue + 1;
        // the set-based path bumps the same column from its current value in the same statement.
        var versionExpression = new Invoke(
            new Member(new NamedTypeReference("Microsoft.EntityFrameworkCore.EF"), "Property"),
            new Variable("x"),
            new Constant(VersionPropertyNameForHandlers())) {
            TypeArguments = [TypeReference.To(typeof(long))],
        };
        chain = new Invoke(new Member(chain, "SetProperty"),
            new Lambda([new Parameter("x")], versionExpression),
            new Lambda([new Parameter("x")],
                new Poly.AbstractSyntax.Nodes.Add(versionExpression, new Constant(1L))));
        statement = ConfiguredAwait(new Invoke(
            new Member(query, "ExecuteUpdateAsync"),
            new Lambda([setCalls], chain),
            new Variable("ct")));
        return true;
    }

    private Node? BulkPropertyDiffers(BulkAssignment assignment) {
        var row = new Variable("x");
        Node property = new Member(row, assignment.PropertyName);
        if (assignment.ValueNode is not Constant { Value: var value })
            return null;
        if (value is string) {
            var dialect = _storageModel.Dialect;
            if (!dialect.SupportsProviderSensitiveStringSql)
                return null;
            Node comparison = new NotEqual(SqlCollate(property), assignment.ValueNode);
            if (dialect.StringEqualityPushdown == Poly.Extensions.Storage.StorageStringEqualityPushdown.BinaryCollationWithLengthGuard) {
                // SQL Server '=' pads trailing spaces under the binary collation; ordinal C# does not.
                // A byte-counted non-Unicode column makes DataLength unsound, so keep the loaded path.
                if (!dialect.SupportsUtf16StringLengthSqlFor(assignment.Column))
                    return null;
                comparison = new SN.Or(
                    comparison,
                    new NotEqual(SqlDataLength(property), SqlDataLength(assignment.ValueNode)));
            }
            return comparison;
        }
        return new NotEqual(property, assignment.ValueNode);
    }

    private bool TryCollectBulkAssignments(
        Entity entity,
        StorageEntity store,
        IReadOnlyList<Effect> effects,
        out List<BulkAssignment> assignments) {
        var collected = new List<BulkAssignment>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (effects.Count == 0 || !Collect(effects)) {
            assignments = [];
            return false;
        }
        assignments = collected;
        return true;

        bool Collect(IReadOnlyList<Effect> current) {
            foreach (var effect in current) {
                switch (effect) {
                    case CompositeEffect composite:
                        if (!Collect(composite.Effects))
                            return false;
                        break;
                    case AssignEffect assign:
                        if (assign.Target is not PropertyAccess target)
                            return false;
                        if (!TryGetEffectiveProperty(entity, target.Name, out var property)) {
                            var match = GetEffectiveProperties(entity).FirstOrDefault(candidate =>
                                string.Equals(candidate.Name, target.Name, StringComparison.OrdinalIgnoreCase));
                            if (match is null)
                                return false;
                            property = match;
                        }
                        if (!seen.Add(property.Name))
                            return false;
                        if (property.Constraints.OfType<Poly.DomainModeling.Ontology.Constraints.UniqueConstraint>().Any()
                            || property.Constraints.Any(constraint => constraint is
                                Poly.DomainModeling.Ontology.Constraints.RangeConstraint
                                or Poly.DomainModeling.Ontology.Constraints.LengthConstraint
                                or Poly.DomainModeling.Ontology.Constraints.PatternConstraint
                                or Poly.DomainModeling.Ontology.Constraints.EqualityConstraint))
                            return false;
                        var column = store.Columns.FirstOrDefault(candidate =>
                            ReferenceEquals(candidate.Source, property)
                            || string.Equals(candidate.Source.Name, property.Name, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(candidate.Name, property.Name, StringComparison.OrdinalIgnoreCase));
                        if (column is null || column.IsEnum || column.IsUnique)
                            return false;
                        if (store.KeyIndex is { Columns: var keyColumns }
                            && keyColumns.Any(key => ReferenceEquals(key, column)
                                || ReferenceEquals(key.Source, property)
                                || string.Equals(key.Name, property.Name, StringComparison.OrdinalIgnoreCase)))
                            return false;
                        if (store.StagePropertyName is { } stageProperty
                            && string.Equals(stageProperty, property.Name, StringComparison.OrdinalIgnoreCase))
                            return false;
                        if (BulkAssignedValueNode(column, assign.Value) is not { } valueNode)
                            return false;
                        collected.Add(new BulkAssignment(DomainTypeMapping.ToPascalCase(property.Name), valueNode, column));
                        break;
                    default:
                        return false;
                }
            }
            return true;
        }
    }

    private static Node? BulkAssignedValueNode(StorageColumn column, DomainExpression expression) {
        if (expression is not Literal { Value: { } literal })
            return null;
        object? converted;
        try {
            converted = literal switch {
                bool value when string.Equals(column.ClrTypeName, "bool", StringComparison.Ordinal) => value,
                string value when string.Equals(column.ClrTypeName, "string", StringComparison.Ordinal) => value,
                long or int or short or byte or sbyte or uint or ulong or ushort => column.ClrTypeName switch {
                    "long" => Convert.ToInt64(literal, System.Globalization.CultureInfo.InvariantCulture),
                    "int" => Convert.ToInt32(literal, System.Globalization.CultureInfo.InvariantCulture),
                    "short" => Convert.ToInt16(literal, System.Globalization.CultureInfo.InvariantCulture),
                    "byte" => Convert.ToByte(literal, System.Globalization.CultureInfo.InvariantCulture),
                    "sbyte" => Convert.ToSByte(literal, System.Globalization.CultureInfo.InvariantCulture),
                    "uint" => Convert.ToUInt32(literal, System.Globalization.CultureInfo.InvariantCulture),
                    "ulong" => Convert.ToUInt64(literal, System.Globalization.CultureInfo.InvariantCulture),
                    "ushort" => Convert.ToUInt16(literal, System.Globalization.CultureInfo.InvariantCulture),
                    "decimal" => Convert.ToDecimal(literal, System.Globalization.CultureInfo.InvariantCulture),
                    "double" => Convert.ToDouble(literal, System.Globalization.CultureInfo.InvariantCulture),
                    "float" => Convert.ToSingle(literal, System.Globalization.CultureInfo.InvariantCulture),
                    _ => null,
                },
                decimal value when string.Equals(column.ClrTypeName, "decimal", StringComparison.Ordinal) => value,
                double value when string.Equals(column.ClrTypeName, "double", StringComparison.Ordinal) => value,
                float value when string.Equals(column.ClrTypeName, "float", StringComparison.Ordinal) => value,
                _ => null,
            };
        }
        catch (OverflowException) {
            return null;
        }
        catch (FormatException) {
            return null;
        }
        return converted is null ? null : new Constant(converted);
    }

    private string VersionPropertyNameForHandlers() {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in _entities) {
            foreach (var property in DirectRelationshipFacts.GetProperties(_domain, entity))
                taken.Add(property.Name);
            foreach (var column in GetStorageEntity(entity).Columns)
                taken.Add(column.Name);
        }
        if (!taken.Contains(DbContextGenerator.VersionProperty))
            return DbContextGenerator.VersionProperty;
        var name = "Poly" + DbContextGenerator.VersionProperty;
        for (var n = 2; taken.Contains(name); n++)
            name = "Poly" + DbContextGenerator.VersionProperty + n;
        return name;
    }

    private TypeDefinitionNode? BuildActionsType(Entity entity, IReadOnlyList<BehaviorAction> actions, string dbContextName, bool createsDirectly) {
        var methods = new List<MethodDefinitionNode>();
        _actionLoadRecords.Clear();
        _actionLoadRecordNames.Clear();
        _actionLoadRecordNames.Add($"{entity.Name}Actions");
        if (createsDirectly && BuildCreateHandlerMethod(entity, dbContextName) is { } createMethod)
            methods.Add(createMethod);
        var dependencies = ContractDependenciesOf(entity, actions);
        foreach (var action in actions) {
            if (BuildActionHandlerMethod(entity, action, dbContextName, dependencies) is { } method)
                methods.Add(method);
            if (Refusal is not null)
                return null;
            if (FindEventActionSubscription(entity, action) is { } subscription) {
                if (subscription.Plan.IsStateless) {
                    if (BuildStatelessEventHandlerMethod(entity, action, subscription) is { } statelessMethod)
                        methods.Add(statelessMethod);
                }
                else {
                    if (BuildInternalEventStatefulMethod(entity, action, subscription, dependencies) is { } eventMethod)
                        methods.Add(eventMethod);
                    if (BuildInternalEventStatefulSyncMethod(entity, action, subscription, dependencies) is { } syncEventMethod)
                        methods.Add(syncEventMethod);
                }
                if (Refusal is not null)
                    return null;
            }
        }
        var compositeKey = DeclaredCompositeKey(entity);
        if (compositeKey is { Count: > 1 }) {
            foreach (var action in actions) {
                if (BuildActionHandlerMethod(entity, action, dbContextName, dependencies, compositeKey,
                        $"{DomainTypeMapping.ToPascalCase(action.Name)}ByKeyAsync") is { } keyMethod)
                    methods.Add(keyMethod);
                if (Refusal is not null)
                    return null;
            }
        }
        if (methods.Count == 0)
            return null;
        var type = HandlerType($"{entity.Name}Actions", dbContextName, methods, dependencies.Values.ToList());
        return _actionLoadRecords.Count == 0 ? type : type with { NestedTypes = [.. _actionLoadRecords] };
    }

    private TypeDefinitionNode BuildQueriesType(Entity entity, IReadOnlyList<string> policies, string dbContextName) {
        var methods = new List<MethodDefinitionNode>();
        var dependencies = QueryDependenciesOf(entity, policies);
        foreach (var policy in policies)
            methods.Add(BuildPolicyQueryMethod(entity, policy, dependencies));
        var compositeKey = DeclaredCompositeKey(entity);
        if (compositeKey is { Count: > 1 }) {
            foreach (var policy in policies) {
                var key = $"{entity.Name}.{policy}";
                if (_catalog?.NeededCompositePolicyMethods is { } needed && !needed.Contains(key))
                    continue;
                methods.Add(BuildPolicyQueryMethod(entity, policy, dependencies, compositeKey,
                    $"{DomainTypeMapping.ToPascalCase(policy)}ByKeyAsync"));
            }
        }
        return HandlerType($"{entity.Name}Queries", dbContextName, methods, dependencies.Values.ToList());
    }

    private TypeDefinitionNode HandlerType(string name, string dbContextName, List<MethodDefinitionNode> methods,
        IReadOnlyList<ContractDependency>? dependencies = null) {
        var dbType = new NamedTypeReference(dbContextName);
        var dbParam = new Parameter("db", dbType);
        var dbField = new Variable("_db");
        var parameters = new List<Parameter> { dbParam };
        var body = new List<Node> { new Assignment(dbField, dbParam) };
        var fields = new List<FieldDefinitionNode> {
            new("_db", dbType, IsReadOnly: true, AccessModifier: Poly.Introspection.AccessModifier.Private),
        };
        foreach (var dependency in (dependencies ?? [])
            .OrderBy(dependency => dependency.Required ? 0 : 1)) {
            Node type = dependency.Required
                ? new NamedTypeReference(dependency.InterfaceName)
                : new OptionalTypeReference(new NamedTypeReference(dependency.InterfaceName));
            var parameter = dependency.Required
                ? new Parameter(dependency.ParameterName, type)
                : new Parameter(dependency.ParameterName, type, new Constant(null!));
            parameters.Add(parameter);
            if (dependency.Required) {
                body.Add(new Invoke(
                    new Member(new NamedTypeReference("ArgumentNullException"), "ThrowIfNull"),
                    new Variable(dependency.ParameterName)));
            }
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
        };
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
        nodes.AddRange(RestoreSubscribersCall(MovesOfCreate(entity), new Variable("ct")));
        nodes.AddRange([
            new Assignment(resultVar, EntityInvocation(
                entity.Name, "Create", new NamedTypeReference(entity.Name), callArgs, new Variable("ct"))),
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
            CrossDomainReadScope(new Block(nodes, [.. locals, resultVar, failureVar]), false),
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

    private void AddArgumentValidationCall(
        List<Node> nodes, List<Node> locals, ISet<string> takenNames, Node returnType, Entity entity,
        Poly.DomainModeling.Ontology.Action action, IReadOnlyDictionary<string, string> entityRefKeyParameters,
        ActionArgumentValidationPlan plan, bool entry, bool client, bool referencesResolved,
        IReadOnlySet<string> validationParameters) {
        var arguments = new List<Node>();
        foreach (var parameter in action.Parameters) {
            if (!validationParameters.Contains(parameter.Name))
                continue;
            arguments.Add(entityRefKeyParameters.TryGetValue(parameter.Name, out var keyName)
                ? new Variable(referencesResolved ? parameter.Name : keyName)
                : new Variable(parameter.Name));
        }
        if (plan.SeparateClientGuards) {
            arguments.Add(new Constant(entry));
            arguments.Add(new Constant(client));
        }
        var localName = FreshLocal(takenNames, "validationFailure");
        var failure = new Variable(localName);
        locals.Add(failure);
        var validationMethodName = ActionArgumentValidation.MethodName(action.Name);
        nodes.Add(new Assignment(failure, EntityInvocation(
            entity.Name, validationMethodName, new NamedTypeReference(entity.Name), arguments, new Variable("ct"))));
        nodes.Add(new IfStatement(
            new NotEqual(failure, new Constant(null!)),
            new Block([new Return(new Invoke(new Member(returnType, "Failure"), failure))])));
    }

    private MethodDefinitionNode? BuildActionHandlerMethod(Entity entity, BehaviorAction action, string dbContextName,
        IReadOnlyDictionary<string, ContractDependency> dependencies,
        IReadOnlyList<Property>? declaredKey = null, string? methodNameOverride = null) {
        var detachedReturn = PlanDetachedCreateReturn(entity, action);
        if (Refusal is not null)
            return null;
        var store = GetStorageEntity(entity);
        var key = RouteKeyFor(store);
        var takenNames = new HashSet<string>(StringComparer.Ordinal) { "ct" };
        foreach (var actionParameter in action.Parameters)
            takenNames.Add(actionParameter.Name);
        var keySpecs = new List<(string ParamName, Node Type, Property? Property)>();
        if (declaredKey is { Count: > 0 }) {
            foreach (var keyProperty in declaredKey) {
                var baseName = DomainTypeMapping.ToCamelCase(keyProperty.Name);
                var paramName = baseName;
                var suffix = 2;
                while (!takenNames.Add(paramName))
                    paramName = baseName + suffix++;
                keySpecs.Add((paramName, ClrTypeNode(ClrTypeName(_domain, keyProperty.Type.TypeName)), keyProperty));
            }
        }
        else {
            var keyParamName = key.Name;
            while (!takenNames.Add(keyParamName))
                keyParamName += "Key";
            keySpecs.Add((keyParamName, ClrTypeNode(key.ClrType), key.Property));
        }
        var keyParamNames = keySpecs.Select(spec => spec.ParamName).ToList();
        var missingPath = declaredKey is { Count: > 0 }
            ? $"{entity.Name}.{DomainTypeMapping.ToCamelCase(declaredKey[0].Name)}"
            : $"{entity.Name}.{key.Name}";
        var keyParam = new Variable(keyParamNames[0]);
        List<Parameter> parameters = [.. keySpecs.Select(spec => new Parameter(spec.ParamName, spec.Type))];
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
        var handlerMethodName = methodNameOverride ?? $"{DomainTypeMapping.ToPascalCase(action.Name)}Async";
        MethodDefinitionNode DefineHandler(Node body) {
            var method = new MethodDefinitionNode(
                handlerMethodName,
                taskType,
                parameters,
                body,
                IsAsync: true);
            // A facts method takes only the authored parameters its body reads; the route keeps the authored
            // signature, as the entity's action method does.
            var referenced = new HashSet<string>(StringComparer.Ordinal);
            CollectReferencedVariables(body, referenced);
            var unread = actionParamNodes
                .Where(parameter => parameters.Contains(parameter) && !referenced.Contains(parameter.Name))
                .Select(parameter => parameter.Name)
                .ToList();
            return unread.Count == 0
                ? method
                : method with { Attributes = [SuppressUnreadAuthoredParameters(unread)] };
        }

        var locals = new List<Node>();
        var nodes = new List<Node>();
        if (DomainModuleLowering.ActionDispatchesContractEventHook(_domain, entity, action.Name)) {
            nodes.Add(new Assignment(
                new Member(Db, "AllowMintedIdRetry"),
                new Constant(false)));
        }
        foreach (var dependency in dependencies.Values.Where(NeedsAccessNullGuard)) {
            nodes.Add(new IfStatement(
                new Equal(new Variable(dependency.FieldName), new Constant(null!)),
                new Block([FailureReturn(returnType, "MissingHandler",
                    new Constant($"No {dependency.InterfaceName} is wired for {entity.Name}.{action.Name}."),
                    new Constant($"{entity.Name}.{action.Name}"))])));
        }
        var entityVar = new Variable("entity");
        var crossMutates = MayMutateAcrossDomain(entity.Name, action.Name);
        var sharesTransaction = DomainModuleLowering.ActionDispatchesContractEventHook(_domain, entity, action.Name)
            || crossMutates;
        var actionNodes = new List<Node>();
        var actionLocals = new List<Node>();
        MethodDefinitionNode FinishAction() {
            if (sharesTransaction) {
                var lambda = new Lambda([], new Block(actionNodes, actionLocals)) { IsAsync = true };
                var call = new Invoke(
                    new Member(new NamedTypeReference("PolyRuntimeStorage", "Poly.Runtime"), "RunEventTransactionAsync"),
                    [Db, lambda, new Variable("ct")]);
                if (!(action.IsVoid || action.ResultTypeName is null))
                    call = call with { TypeArguments = [HandlerParameterType(action.ResultTypeName!)] };
                nodes.Add(new Return(ConfiguredAwait(call)));
            }
            else {
                nodes.AddRange(actionNodes);
            }
            return DefineHandler(CrossDomainReadScope(new Block(nodes, locals), dependencies.Count > 0));
        }

        var guardPlan = FindActionGuardPlan(entity, action);
        var actionDefinition = guardPlan?.Definition;
        var validationPlan = actionDefinition is null
            ? null
            : ActionArgumentValidation.Plan(entity, actionDefinition, _domain, _analysis, guardPlan!.HasStageGate);
        if (validationPlan is { HasPrimaryMethod: false })
            validationPlan = null;
        var validationParameters = validationPlan is null || actionDefinition is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : ActionArgumentValidation.ParameterNames(entity, actionDefinition, _domain, _analysis, validationPlan)
                .ToHashSet(StringComparer.Ordinal);
        var factPlan = PlanHandlerFacts(entity, action, keyParamNames);
        var (guardCollections, reads) = PlanActionReads(factPlan);
        var thisReads = reads.Roots.FirstOrDefault(root => root.Name == "this")?.Children ?? [];
        // A body that loads every collection a fact reads gets nothing from a subquery: the entity method computes
        // those aggregates over the rows it loads.
        if (factPlan is not null
            && factPlan.Facts.All(fact => thisReads.Any(node => string.Equals(node.Navigation, fact.Navigation, StringComparison.Ordinal)))) {
            factPlan = null;
            (guardCollections, reads) = PlanActionReads(null);
            thisReads = reads.Roots.FirstOrDefault(root => root.Name == "this")?.Children ?? [];
        }
        if (guardCollections is not null || factPlan is not null)
            _handlersNeedLinq = true;
        (GuardCollectionPlan? Guards, ActionReads Reads) PlanActionReads(HandlerFactPlan? facts) {
            var guards = FindGuardCollectionPlan(entity, action, keyParamNames, facts?.Decided);
            return (guards, guards is not null || facts is not null
                ? ReadsOf(entity, action, guards?.IgnoredNodes, guards?.IgnoredEffectConditionNodes, facts?.Decided)
                : ReadsOf(entity, action));
        }
        var guardIncludes = guardCollections?.CollectionIncludes
            .Where(include => !thisReads.Any(node => string.Equals(node.Navigation, include.Navigation, StringComparison.Ordinal)))
            .ToList();
        var normalizedGuardDateTimes = new List<NormalizedDateTimeParameter>();
        if (guardCollections is { NormalizedDateTimes.Count: > 0 }) {
            var referenced = new HashSet<string>(StringComparer.Ordinal);
            foreach (var include in guardIncludes ?? []) {
                CollectReferencedVariables(include.Predicate, referenced);
                CollectReferencedVariables(include.TakeBound, referenced);
            }
            foreach (var normalized in guardCollections.NormalizedDateTimes)
                if (referenced.Contains(normalized.LocalName))
                    normalizedGuardDateTimes.Add(normalized);
        }
        foreach (var normalized in factPlan?.NormalizedDateTimes ?? [])
            if (!normalizedGuardDateTimes.Any(existing => string.Equals(existing.LocalName, normalized.LocalName, StringComparison.Ordinal)))
                normalizedGuardDateTimes.Add(normalized);
        var query = BuildLoadedQuery(DbMember(Pluralizer.Pluralize(entity.Name)), entity.Name, thisReads, guardIncludes,
            noTracking: IsReadOnlyBehaviorAction(entity, action));
        Node routePredicate = declaredKey is { Count: > 0 }
            ? DeclaredKeyPredicate(declaredKey, keySpecs.Select(spec => (spec.ParamName, spec.Type, spec.Property!)).ToList(), new Variable("x"))
            : RouteKeyPredicate(entity, store, key, new Variable("x"), new Variable(keyParamNames[0]));
        Node BuildEntityLoad() =>
            ConfiguredAwait(new Invoke(
                new Member(query, "SingleOrDefaultAsync"),
                new Lambda([new Parameter("x")], routePredicate),
                new Variable("ct")));
        // The entity method checks value-type payloads first, then required references, then its
        // other guards; the handler runs the same shared validation before any query so a bad payload
        // never loses to a client guard or a missing row.
        if (validationPlan is not null && actionDefinition is not null && validationPlan.PrimaryBeforeReferences)
            AddArgumentValidationCall(nodes, locals, takenNames, returnType, entity, actionDefinition,
                entityRefKeyParameters, validationPlan, entry: true,
                client: !validationPlan.SeparateClientGuards, referencesResolved: false, validationParameters);
        // Entity-reference action parameters arrive as their target's route key. Resolve each one inside
        // this DbContext, loading the navigations the action reads through it, so the domain action always
        // receives a tracked graph (a missing key is a typed MissingTarget, never a fabricated instance).
        // A handler that shares the event transaction joins a joinable ambient transaction before its first
        // query, so a separate same-target connection reads the caller's uncommitted writes.
        if (sharesTransaction)
            nodes.Add(JoinAmbientTransactionCall());
        var entityRefReads = entityRefParameters.Count == 0 ? null : reads;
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
        if (validationPlan is not null && actionDefinition is not null) {
            if (validationPlan.SeparateClientGuards)
                AddArgumentValidationCall(nodes, locals, takenNames, returnType, entity, actionDefinition,
                    entityRefKeyParameters, validationPlan, entry: false, client: true, referencesResolved: true,
                    validationParameters);
            else if (!validationPlan.PrimaryBeforeReferences)
                AddArgumentValidationCall(nodes, locals, takenNames, returnType, entity, actionDefinition,
                    entityRefKeyParameters, validationPlan, entry: true, client: true, referencesResolved: true,
                    validationParameters);
        }
        foreach (var normalized in normalizedGuardDateTimes) {
            var local = new Variable(normalized.LocalName);
            locals.Add(local);
            nodes.Add(new Assignment(local, new Invoke(
                new Member(new TypeReference("Poly.Runtime.DateTimeInstant"), "ToUtc"),
                new Variable(normalized.ParameterName))));
        }
        Variable? loadedVar = null;
        if (factPlan is not null) {
            // The root and every aggregate fact in one SELECT: the root stays tracked for the save, and no child
            // row is loaded for a fact.
            loadedVar = new Variable(FreshLocal(takenNames, "loaded"));
            locals.Add(loadedVar);
            nodes.Add(new Assignment(loadedVar,
                BuildFactProjectionLoad(query, routePredicate, AddActionLoadRecord(entity, action, factPlan), factPlan)));
            nodes.Add(new IfStatement(
                new Equal(loadedVar, new Constant(null!)),
                new Block([FailureReturn(returnType, "MissingTarget",
                    new Constant($"{entity.Name} not found."),
                    new Constant(missingPath))])));
            locals.Add(entityVar);
            nodes.Add(new Assignment(entityVar, new Member(loadedVar, "Entity")));
        }
        else {
            locals.Add(entityVar);
            nodes.Add(new Assignment(entityVar, BuildEntityLoad()));
            nodes.Add(new IfStatement(
                new Equal(entityVar, new Constant(null!)),
                new Block([FailureReturn(returnType, "MissingTarget",
                    new Constant($"{entity.Name} not found."),
                    new Constant(missingPath))])));
        }
        var restoreCall = RestoreSubscribersCall(MovesOfAction(entity, action.Name), new Variable("ct")).ToList();
        if (sharesTransaction)
            actionNodes.AddRange(restoreCall);
        else
            nodes.AddRange(restoreCall);

        var invokeArgs = factPlan is not null
            ? TryBuildFactsInvokeArguments(entity, action, factPlan, actionParamNodes, loadedVar!, dependencies)
            : TryBuildActionInvokeArguments(entity, action, actionParamNodes, dependencies);
        if (invokeArgs is null)
            return null;
        var resultVar = new Variable("result");
        if (sharesTransaction)
            actionLocals.Add(resultVar);
        else
            locals.Add(resultVar);
        var entityMethodName = factPlan is not null ? factPlan.FactsMethod.Name : action.Name;
        actionNodes.Add(new Assignment(resultVar, EntityInvocation(
            entity.Name, entityMethodName, entityVar, invokeArgs, new Variable("ct"))));
        var capturedCreatedTargets = CapturedCreatedTargets(entity);
        Variable? createdItems = null;
        if (capturedCreatedTargets.Count > 0) {
            createdItems = new Variable("__createdItems");
            if (sharesTransaction)
                actionLocals.Add(createdItems);
            else
                locals.Add(createdItems);
            actionNodes.Add(new Assignment(createdItems,
                new Invoke(new Member(entityVar, "__TakeCreated"))));
        }
        if (IsActionReadOnly(entity, action) && !crossMutates) {
            actionNodes.Add(new Return(resultVar));
            return FinishAction();
        }
        actionNodes.Add(new IfStatement(
            new Poly.AbstractSyntax.Nodes.Not(new Member(resultVar, "IsSuccess")),
            new Block([new Return(resultVar)])));
        if (createdItems is not null && capturedCreatedTargets.Count > 0) {
            var createdItem = new Variable("__createdItem");
            var loopBody = new List<Node>();
            for (var index = 0; index < capturedCreatedTargets.Count; index++) {
                var target = capturedCreatedTargets[index];
                var item = new Variable($"__created{index}");
                var check = new IfStatement(
                    new TypeIs(new Variable(createdItem.Name), new NamedTypeReference(target.Name)) {
                        VariableName = item.Name
                    },
                    new Block([new IfStatement(
                        new Equal(
                            new Member(new Invoke(DbMember("Entry"), item), "State"),
                            new Member(new NamedTypeReference("EntityState"), "Detached")),
                        new Block([
                            new Invoke(new Member(DbMember(Pluralizer.Pluralize(target.Name)), "Add"), item)
                        ]))]));
                loopBody.Add(check);
            }
            actionNodes.Add(new ForEachLoop(createdItem, createdItems, new Block(loopBody)));
        }
        else if (capturedCreatedTargets.Count == 0
            && action.ResultTypeName is { } returnedTypeName
            && DroppedCollectionCreatedTargets(entity, action).Any(target =>
                string.Equals(target.Name, returnedTypeName, StringComparison.Ordinal))) {
            var resultValue = new Member(resultVar, "Value");
            actionNodes.Add(new IfStatement(
                new Equal(
                    new Member(new Invoke(DbMember("Entry"), resultValue), "State"),
                    new Member(new NamedTypeReference("EntityState"), "Detached")),
                new Block([
                    new Invoke(new Member(DbMember(Pluralizer.Pluralize(returnedTypeName)), "Add"), resultValue)
                ])));
        }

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

    private static void CollectReferencedVariables(Node? node, HashSet<string> names) {
        if (node is null)
            return;
        if (node is Variable variable)
            names.Add(variable.Name);
        foreach (var child in node.Children)
            if (child is not null)
                CollectReferencedVariables(child, names);
    }

    private MethodDefinitionNode BuildPolicyQueryMethod(
        Entity entity, string policyName, IReadOnlyDictionary<string, ContractDependency> dependencies,
        IReadOnlyList<Property>? declaredKey = null, string? methodNameOverride = null) {
        var store = GetStorageEntity(entity);
        var key = RouteKeyFor(store);
        var takenNames = new HashSet<string>(StringComparer.Ordinal) { "ct" };
        var keySpecs = new List<(string ParamName, Node Type, Property? Property)>();
        if (declaredKey is { Count: > 0 }) {
            foreach (var keyProperty in declaredKey) {
                var baseName = DomainTypeMapping.ToCamelCase(keyProperty.Name);
                var paramName = baseName;
                var suffix = 2;
                while (!takenNames.Add(paramName))
                    paramName = baseName + suffix++;
                keySpecs.Add((paramName, ClrTypeNode(ClrTypeName(_domain, keyProperty.Type.TypeName)), keyProperty));
            }
        }
        else {
            var keyParamName = key.Name;
            while (!takenNames.Add(keyParamName))
                keyParamName += "Key";
            keySpecs.Add((keyParamName, ClrTypeNode(key.ClrType), key.Property));
        }
        var keyParamNames = keySpecs.Select(spec => spec.ParamName).ToList();
        var missingPath = declaredKey is { Count: > 0 }
            ? $"{entity.Name}.{DomainTypeMapping.ToCamelCase(declaredKey[0].Name)}"
            : $"{entity.Name}.{key.Name}";
        List<Parameter> parameters = [
            .. keySpecs.Select(spec => new Parameter(spec.ParamName, spec.Type)),
            CancellationTokenParameter(),
        ];
        var ct = new Variable("ct");
        var resultType = new NamedTypeReference("DomainResult", "Poly.Runtime",
            TypeArguments: [TypeReference.To(typeof(bool))]);
        var missing = new Invoke(new Member(resultType, "Failure"),
            FailureReturnExpression("MissingTarget",
                new Constant($"{entity.Name} not found."),
                new Constant(missingPath)));
        var policy = entity.Policies
            .Concat(entity.Stages.SelectMany(stage => stage.Policies))
            .FirstOrDefault(candidate => string.Equals(candidate.Name, policyName, StringComparison.Ordinal));

        var nodes = new List<Node>();
        var locals = new List<Node>();
        foreach (var dependency in dependencies.Values.Where(NeedsAccessNullGuard)) {
            nodes.Add(new IfStatement(
                new Equal(new Variable(dependency.FieldName), new Constant(null!)),
                new Block([new Return(new Invoke(new Member(resultType, "Failure"),
                    FailureReturnExpression("MissingHandler",
                        new Constant($"No {dependency.InterfaceName} is wired for {entity.Name}.{policyName}."),
                        new Constant($"{entity.Name}.{policyName}"))))])));
        }
        var x = new Variable("x");
        Node BuildKeyPredicate(Node row) => declaredKey is { Count: > 0 }
            ? DeclaredKeyPredicate(declaredKey, keySpecs.Select(spec => (spec.ParamName, spec.Type, spec.Property!)).ToList(), row)
            : RouteKeyPredicate(entity, store, key, row, new Variable(keyParamNames[0]));
        var predicate = policy is null ? null : TryTranslatePolicyPredicate(entity, x, policy.Expression);
        if (predicate is not null && !IsAsyncEntityMethod(entity.Name, policyName)) {
            _handlersNeedLinq = true;
            // One no-tracking scalar query answers both existence and the policy value: null means no
            // aggregate (MissingTarget), true/false its SQL-evaluated value. No tracked graph is loaded.
            Node query = new Invoke(new Member(DbMember(Pluralizer.Pluralize(entity.Name)), "AsNoTracking"));
            query = new Invoke(new Member(query, "Where"),
                new Lambda([new Parameter("x")], BuildKeyPredicate(x)));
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
            ActionReads reads;
            try {
                reads = ReadsOfPolicy(entity, policyName);
            }
            catch (ActionReadsRefusedException ex) {
                // #1718: a provider-sensitive predicate refused SQL pushdown has no sound in-memory
                // fallback for this policy shape; fail closed with the reason instead of emitting a query.
                Refusal = new ArtifactRefusal(
                    $"Policy query '{entity.Name}.{policyName}' cannot promise provider parity in SQL and its "
                    + $"in-memory fallback cannot be generated: {ex.Message}",
                    policy is not null ? DomainElementPath.Resolve(_domain, policy) : DomainElementPath.Resolve(_domain, entity),
                    policy?.Location ?? entity.Location ?? _domain.Location);
                return new MethodDefinitionNode(
                    methodNameOverride ?? $"{DomainTypeMapping.ToPascalCase(policyName)}Async",
                    new NamedTypeReference(TaskTypeName, TypeArguments: [resultType]),
                    parameters,
                    new Block([new Return(missing)]),
                    IsAsync: true);
            }
            var thisReads = reads.Roots.FirstOrDefault(root => root.Name == "this")?.Children ?? [];
            var entityVar = new Variable("entity");
            var query = BuildLoadedQuery(DbMember(Pluralizer.Pluralize(entity.Name)), entity.Name, thisReads,
                noTracking: true);
            var load = new Await(new Invoke(
                new Member(new Invoke(
                    new Member(query, "SingleOrDefaultAsync"),
                    new Lambda([new Parameter("x")], BuildKeyPredicate(new Variable("x"))),
                    ct), "ConfigureAwait"),
                new Constant(false)));
            nodes.Add(new Assignment(entityVar, load));
            nodes.Add(new IfStatement(
                new Equal(entityVar, new Constant(null!)),
                new Block([new Return(missing)])));
            var policyArgs = TryBuildPolicyInvokeArguments(entity, policyName, dependencies);
            var policyCall = EntityInvocation(
                entity.Name, policyName, entityVar, policyArgs, new Variable("ct"));
            nodes.Add(new Return(new Invoke(new Member(resultType, "Success"), policyCall)));
            locals.Add(entityVar);
        }

        return new MethodDefinitionNode(
            methodNameOverride ?? $"{DomainTypeMapping.ToPascalCase(policyName)}Async",
            new NamedTypeReference(TaskTypeName, TypeArguments: [resultType]),
            parameters,
            CrossDomainReadScope(new Block(nodes, locals), dependencies.Count > 0),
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

    private sealed record ContractDependency(string InterfaceName, string ParameterName, string FieldName, bool Required);

    private bool NeedsAccessNullGuard(ContractDependency dependency) =>
        !dependency.Required && CrossDomainPlan.IsAccessInterface(dependency.InterfaceName);

    private static Node DeclaredKeyPredicate(
        IReadOnlyList<Property> keyProperties, IReadOnlyList<(string ParamName, Node Type, Property Property)> specs, Node row) {
        Node? predicate = null;
        for (var i = 0; i < keyProperties.Count; i++) {
            var equal = new Equal(new Member(row, keyProperties[i].Name), new Variable(specs[i].ParamName));
            predicate = predicate is null ? equal : new Poly.AbstractSyntax.Nodes.And(predicate, equal);
        }
        return predicate!;
    }

    private static IReadOnlyList<Property>? DeclaredCompositeKey(Entity entity) {
        if (entity.KeyProperties.Count <= 1)
            return null;
        return entity.KeyProperties.Select(name => entity.Properties.FirstOrDefault(property =>
            string.Equals(property.Name, name, StringComparison.Ordinal))).ToList() is var properties
            && properties.All(property => property is not null)
                ? properties.Select(property => property!).ToList()
                : null;
    }

    private IReadOnlyDictionary<string, ContractDependency> ContractDependenciesOf(Entity entity, IReadOnlyList<BehaviorAction> actions) =>
        CollectContractDependencies(
            entity,
            actions.Select(action => (
                action.Name,
                (IReadOnlySet<string>)action.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal))));

    private IReadOnlyDictionary<string, ContractDependency> QueryDependenciesOf(Entity entity, IReadOnlyList<string> policies) =>
        CollectContractDependencies(
            entity,
            policies.Select(policy => (policy, (IReadOnlySet<string>)new HashSet<string>(StringComparer.Ordinal))));

    private IReadOnlyDictionary<string, ContractDependency> CollectContractDependencies(
        Entity entity, IEnumerable<(string MethodName, IReadOnlySet<string> Authored)> calls) {
        var result = new Dictionary<string, ContractDependency>(StringComparer.Ordinal);
        var usedNames = new HashSet<string>(StringComparer.Ordinal) { "db", "_db" };
        foreach (var (methodName, authored) in calls) {
            var module = ModuleMethod(entity, methodName);
            if (module?.Parameters is not { Count: > 0 } parameters)
                continue;
            foreach (var parameter in parameters) {
                if (authored.Contains(parameter.Name)
                    || string.Equals(parameter.Name, "db", StringComparison.Ordinal)
                    || IsStoragePortType(parameter.TypeReference))
                    continue;
                if (ContractInterfaceName(parameter.TypeReference) is not { } interfaceName
                    || !IsContractInterface(interfaceName)) {
                    RefuseUnsupportedHandlerParameter(entity, methodName, parameter.Name);
                    continue;
                }
                if (result.ContainsKey(interfaceName))
                    continue;
                var parameterName = parameter.Name;
                var suffix = 2;
                while (!usedNames.Add(parameterName))
                    parameterName = parameter.Name + suffix++;
                result[interfaceName] = new ContractDependency(
                    interfaceName, parameterName, "_" + parameterName,
                    CrossDomainPlan.IsAccessInterface(interfaceName)
                    && _analysis.GetMetadata<Poly.Extensions.Http.HttpSurfaceMetadata>(_domain) is null);
            }
        }
        return result;
    }

    private List<Node> TryBuildPolicyInvokeArguments(
        Entity entity, string policyName, IReadOnlyDictionary<string, ContractDependency> dependencies) {
        var module = ModuleMethod(entity, policyName);
        if (module?.Parameters is not { Count: > 0 } parameters)
            return [];
        var arguments = new List<Node>();
        foreach (var parameter in parameters) {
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
            RefuseUnsupportedHandlerParameter(entity, policyName, parameter.Name);
            return [];
        }
        return arguments;
    }

    private static string? ContractInterfaceName(Node? type) => type switch {
        OptionalTypeReference optional => ContractInterfaceName(optional.InnerType),
        NamedTypeReference named => named.TypeName,
        TypeReference reference => reference.TypeName,
        _ => null,
    };

    private bool IsContractInterface(string name) =>
        CrossDomainPlan.IsAccessInterface(name)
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
                if (navigation is not null && !navigation.IsEmitted)
                    continue;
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
        var collectionBranches = new Dictionary<string, int?>(StringComparer.Ordinal);
        var maxJoinDepth = 1;
        var columnWidth = _storageLookup.TryGetValue(rootEntity, out var rootStore) ? rootStore.Columns.Count : 1;
        var countedEntities = new HashSet<string>(StringComparer.Ordinal) { rootEntity };
        void AddWidth(string? entityName) {
            if (entityName is null || !countedEntities.Add(entityName))
                return;
            if (_storageLookup.TryGetValue(entityName, out var store))
                columnWidth += store.Columns.Count;
        }
        void AddBranch(string key, int? bound, int depth) {
            if (collectionBranches.TryGetValue(key, out var existing)) {
                if (existing is null || bound is null)
                    collectionBranches[key] = null;
                else
                    collectionBranches[key] = Math.Max(existing.Value, bound.Value);
            }
            else {
                collectionBranches[key] = bound;
            }
            maxJoinDepth = Math.Max(maxJoinDepth, depth);
        }
        foreach (var path in paths) {
            for (var i = 0; i < path.Count; i++) {
                AddWidth(path[i].TargetEntity);
                if (!path[i].IsCollection)
                    continue;
                var depth = path.Take(i + 1).Count(step => step.IsCollection);
                AddBranch(i + ":" + string.Join('/', path.Take(i + 1).Select(step => step.Navigation)), null, depth);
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
            var includeNav = FindStorageNavigation(_storageLookup.GetValueOrDefault(rootEntity), include.Navigation);
            if (includeNav is { IsEmitted: false })
                continue;
            int? takeBound = include.TakeBound is Constant { Value: int bound } ? bound
                : include.TakeBound is Constant { Value: long longBound } ? (int)Math.Min(int.MaxValue, longBound)
                : null;
            AddBranch("0:" + include.Navigation, takeBound, 1);
            if (includeNav is not null)
                AddWidth(includeNav.TargetEntityName);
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
        // Adaptive single-vs-split choice from collection branch count, fan-out bounds, join depth
        // and selected column width; the thresholds live in QueryShapePlanner.
        if (QueryShapePlanner.ShouldSplit(
                collectionBranches.Count,
                [.. collectionBranches.Values],
                maxJoinDepth,
                columnWidth))
            query = new Invoke(new Member(query, "AsSplitQuery"));
        else if (collectionBranches.Count >= 2)
            query = new Invoke(new Member(query, "AsSingleQuery"));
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
        string Table, string[] KeyColumns, string ElementPath, string Violation);

    private sealed record MintedColumnCandidate(
        string Entity, string Table, string DbColumn, string Property, string Violation, string Prefix, string Form);

    private IReadOnlyList<UniqueColumnCandidate> AllUniqueColumns() {
        var result = new List<UniqueColumnCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in _entities) {
            if (!_storageLookup.TryGetValue(entity.Name, out var store))
                continue;
            // Minted identities are included too: a collision the database reports still maps to a
            // typed Unique failure once bounded minted-id retries are spent.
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

    private IReadOnlyList<MintedColumnCandidate> AllMintedColumns() {
        var result = new List<MintedColumnCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in _entities) {
            if (!_storageLookup.TryGetValue(entity.Name, out var store))
                continue;
            foreach (var column in store.Columns) {
                if (!DbContextGenerator.IsPolyMinted(column))
                    continue;
                var unique = column.IsUnique
                    || (store.KeyIndex is { IsUnique: true } key
                        && key.Columns.Any(candidate => string.Equals(candidate.Name, column.Name, StringComparison.Ordinal)));
                if (!unique || !seen.Add(entity.Name + "." + column.Name))
                    continue;
                var prefixed = column.Constraints.OfType<Poly.DomainModeling.Ontology.Constraints.PrefixedConstraint>()
                    .FirstOrDefault();
                result.Add(new MintedColumnCandidate(
                    entity.Name, store.TableName, column.ColumnName, column.Name,
                    UniqueConstraintCompiler.Violation(entity.Name, column.Name),
                    prefixed?.Prefix ?? "",
                    prefixed is not null ? "prefixed" : "guid"));
            }
        }
        return result;
    }

    private IReadOnlyList<UniqueIndexCandidate> AllUniqueIndexes() {
        var result = new List<UniqueIndexCandidate>();
        UniqueIndexCandidate Candidate(
            string entityName, string table, IEnumerable<string> columns,
            IEnumerable<string> violationColumns) {
            var columnList = columns.ToList();
            return new UniqueIndexCandidate(
                table, [.. columnList], entityName,
                UniqueConstraintCompiler.Violation(entityName, string.Join(", ", violationColumns)));
        }
        foreach (var entity in _entities) {
            if (!_storageLookup.TryGetValue(entity.Name, out var store))
                continue;
            if (store.KeyIndex is { IsUnique: true, Columns.Count: > 1 } keyIndex) {
                result.Add(Candidate(
                    entity.Name,
                    store.TableName,
                    keyIndex.Columns.Select(column => column.ColumnName),
                    keyIndex.Columns.Select(column => column.Name)));
            }
        }
        foreach (var scoped in _storageModel.ScopedUniqueIndexes) {
            result.Add(Candidate(
                scoped.EntityName,
                scoped.TableName,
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

    private Node SharedSaveCallSync(Entity entity, Node keyExpr) =>
        new Invoke(
            new Member(new NamedTypeReference(HandlerSupportName()), "Save"),
            Db, new Constant(entity.Name), keyExpr);

    private TypeDefinitionNode BuildHandlerSupportType() {
        var stringType = TypeReference.To(typeof(string));
        var failureType = new OptionalTypeReference(new NamedTypeReference("DomainFailure", "Poly.Runtime"));
        var columns = AllUniqueColumns();
        var indexes = AllUniqueIndexes();
        var minted = AllMintedColumns();

        // Unique metadata is flattened into string arrays instead of nested record/class types: the
        // per-domain support stays a single class holding only its own metadata, while the generic
        // save/unique/transaction helpers live once in Poly.Runtime.PolyRuntimeStorage.
        var columnElements = new List<CollectionElement>();
        foreach (var column in columns) {
            columnElements.Add(new CollectionElement(new Constant(column.Table)));
            columnElements.Add(new CollectionElement(new Constant(column.DbColumn)));
            columnElements.Add(new CollectionElement(new Constant(column.Column)));
            columnElements.Add(new CollectionElement(new Constant($"{column.Entity}.{column.Column}")));
            columnElements.Add(new CollectionElement(new Constant(column.Violation)));
        }
        var uniqueColumnsField = new FieldDefinitionNode(
            "UniqueColumns",
            new TypeReference("string[]"),
            DefaultValue: new CollectionExpression(columnElements),
            IsStatic: true,
            IsReadOnly: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);

        var indexElements = new List<CollectionElement>();
        foreach (var index in indexes) {
            indexElements.Add(new CollectionElement(new Constant(index.Table)));
            indexElements.Add(new CollectionElement(new Constant(string.Join(",", index.KeyColumns))));
            indexElements.Add(new CollectionElement(new Constant(index.ElementPath)));
            indexElements.Add(new CollectionElement(new Constant(index.Violation)));
        }
        var uniqueIndexesField = new FieldDefinitionNode(
            "UniqueIndexes",
            new TypeReference("string[]"),
            DefaultValue: new CollectionExpression(indexElements),
            IsStatic: true,
            IsReadOnly: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);

        var mintedElements = new List<CollectionElement>();
        foreach (var entry in minted) {
            mintedElements.Add(new CollectionElement(new Constant(entry.Entity)));
            mintedElements.Add(new CollectionElement(new Constant(entry.Table)));
            mintedElements.Add(new CollectionElement(new Constant(entry.DbColumn)));
            mintedElements.Add(new CollectionElement(new Constant(entry.Property)));
            mintedElements.Add(new CollectionElement(new Constant($"{entry.Entity}.{entry.Property}")));
            mintedElements.Add(new CollectionElement(new Constant(entry.Violation)));
            mintedElements.Add(new CollectionElement(new Constant(entry.Prefix)));
            mintedElements.Add(new CollectionElement(new Constant(entry.Form)));
        }
        var mintedColumnsField = new FieldDefinitionNode(
            "MintedColumns",
            new TypeReference("string[]"),
            DefaultValue: new CollectionExpression(mintedElements),
            IsStatic: true,
            IsReadOnly: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);

        var methods = new List<MethodDefinitionNode> {
            BuildSharedSaveMethod(stringType, failureType),
            BuildSharedSaveSyncMethod(stringType, failureType),
        };

        return new TypeDefinitionNode(
            HandlerSupportName(),
            Constructors: null,
            Methods: methods,
            Fields: [uniqueColumnsField, uniqueIndexesField, mintedColumnsField],
            AccessModifier: Poly.Introspection.AccessModifier.Internal) {
            IsStatic = true,
            BlankLineBetweenMembers = true,
        };
    }

    private MethodDefinitionNode BuildSharedSaveMethod(Node stringType, Node failureType) {
        var db = new NamedTypeReference("DbContext");
        var dbVar = new Parameter("db", db);
        var entityParam = new Parameter("entity", stringType);
        var keyParam = new Parameter("key", new OptionalTypeReference(TypeReference.To(typeof(object))));
        var ctParam = new Parameter("ct", new NamedTypeReference("CancellationToken"));
        var call = new Invoke(
            new Member(new NamedTypeReference("PolyRuntimeStorage", "Poly.Runtime"), "SaveAsync"),
            [new Variable("db"), new Variable("entity"), new Variable("key"), new Variable("ct"),
             new Variable("UniqueColumns"), new Variable("UniqueIndexes"), new Variable("MintedColumns")]);
        return new MethodDefinitionNode(
            "SaveAsync",
            new NamedTypeReference("Task", TypeArguments: [failureType]),
            [dbVar, entityParam, keyParam, ctParam],
            new Block([new Return(call)]),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Internal);
    }

    private MethodDefinitionNode BuildSharedSaveSyncMethod(Node stringType, Node failureType) {
        var db = new NamedTypeReference("DbContext");
        var dbVar = new Parameter("db", db);
        var entityParam = new Parameter("entity", stringType);
        var keyParam = new Parameter("key", new OptionalTypeReference(TypeReference.To(typeof(object))));
        var call = new Invoke(
            new Member(new NamedTypeReference("PolyRuntimeStorage", "Poly.Runtime"), "Save"),
            [new Variable("db"), new Variable("entity"), new Variable("key"),
             new Variable("UniqueColumns"), new Variable("UniqueIndexes"), new Variable("MintedColumns")]);
        return new MethodDefinitionNode(
            "Save",
            failureType,
            [dbVar, entityParam, keyParam],
            new Block([new Return(call)]),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Internal);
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
                case InvokeActionEffect invoke when _analysis.GetMetadata<CrossDomainInvokeMetadata>(invoke) is { } cross:
                    if (!cross.Action.IsReadOnly)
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
