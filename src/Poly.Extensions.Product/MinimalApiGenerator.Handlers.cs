using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Extensions.CSharp;
using Poly.Extensions.Storage;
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
            var subscriptionEntries = SubscriptionPlanEntriesFor(entity);
            if ((actions.Count > 0 || createsDirectly || subscriptionEntries.Count > 0)
                && BuildActionsType(entity, actions, dbContextName, createsDirectly) is { } actionsType) {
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
            if (actions.Count > 0 || CreatesDirectHandy(entity) || SubscriptionPlanEntriesFor(entity).Count > 0)
                names.Add($"{entity.Name}Actions");
            if (PolicyNamesOf(entity).Count > 0)
                names.Add($"{entity.Name}Queries");
        }
        return names;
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

    private static Node DefaultArgument() => new NullForgiving(new Default());

    private static AttributeNode SuppressUnreadAuthoredParameters(IReadOnlyList<string> names) => new(
        "System.Diagnostics.CodeAnalysis.SuppressMessage(\"Style\", \"IDE0060:Remove unused parameter\", Justification = "
        + $"\"Public DSL action signature preserves authored parameter(s): {string.Join(", ", names)}.\")",
        []);

    private static Node SuccessExpression(Node returnType, bool isVoid) => isVoid
        ? new Invoke(new Member(returnType, "Success"))
        : new Invoke(new Member(returnType, "Success"), new NullForgiving(new Default()));

    private static AttributeNode AggressiveInliningAttribute() => new(
        "System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)",
        []);

    /// <summary>Splits a handler into a non-async listener-gated wrapper and an unchanged private async core.
    /// With no listener attached the wrapper calls the core directly with no scope, state machine, lambda or
    /// try/finally, so tracing costs effectively nothing.</summary>
    private static IReadOnlyList<MethodDefinitionNode> WithTracing(MethodDefinitionNode method, string traceMethod, params string[] arguments) {
        var body = method.Body ?? throw new InvalidOperationException($"Generated method '{method.Name}' has no body to trace.");
        var coreName = method.Name + "Core";
        Invoke CoreCall() => new(
            new Member(new ThisReference(), coreName),
            [.. (method.Parameters ?? []).Select(parameter => (Node)new Variable(parameter.Name))]);
        Node TraceCall() => new Invoke(
            new Member(new NamedTypeReference("PolyRuntimeTracing", "Poly.Runtime"), traceMethod),
            [
                .. arguments.Select(argument => (Node)new Constant(argument)),
                new Variable("ct"),
                new Lambda([], CoreCall()),
            ]);
        var wrapperBody = new Block([
            new Return(new Conditional(
                new Invoke(new Member(new NamedTypeReference("PolyRuntimeTracing", "Poly.Runtime"), "IsEnabled")),
                TraceCall(),
                CoreCall())),
        ]);
        var wrapper = method with {
            Body = wrapperBody,
            IsAsync = false,
            Attributes = [AggressiveInliningAttribute()],
        };
        var core = method with {
            Name = coreName,
            Body = body,
            AccessModifier = Poly.Introspection.AccessModifier.Private,
        };
        return [wrapper, core];
    }

    private sealed record BulkAssignment(string PropertyName, Node ValueNode, StorageColumn Column);

    private Node? BulkPropertyDiffers(BulkAssignment assignment) {
        var row = new Variable("x");
        Node property = new Member(row, assignment.PropertyName);
        if (assignment.ValueNode is Constant { Value: null })
            return null;
        if (string.Equals(assignment.Column.ClrTypeName, "string", StringComparison.Ordinal)) {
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
        _actionLoadRecordByAction.Clear();
        _actionLoadRecordNames.Add($"{entity.Name}Actions");
        var subscriptionEntries = SubscriptionPlanEntriesFor(entity);
        var dependencyCalls = new List<(string MethodName, IReadOnlySet<string> Authored)>(
            actions.Select(action => (
                action.Name,
                (IReadOnlySet<string>)action.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal))));
        if (createsDirectly && DomainModuleLowering.EntityCreateDispatchesSubscriptionHook(_domain, entity)) {
            var createModule = ModuleMethod(entity, "Create");
            var createAuthored = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parameter in createModule?.Parameters ?? []) {
                if (string.Equals(parameter.Name, "db", StringComparison.Ordinal)
                    || IsStoragePortType(parameter.TypeReference))
                    continue;
                if (ContractInterfaceName(parameter.TypeReference) is { } interfaceName
                    && IsContractInterface(interfaceName))
                    continue;
                createAuthored.Add(parameter.Name);
            }
            dependencyCalls.Add(("Create", createAuthored));
        }
        foreach (var entry in subscriptionEntries) {
            var authored = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < entry.CarriedFields.Count; index++)
                authored.Add(SubscriptionHookFacts.CarriedParameterName(index));
            dependencyCalls.Add((ApplyMethodName(entity, entry), authored));
        }
        var dependencies = CollectContractDependencies(entity, dependencyCalls);
        if (createsDirectly && BuildCreateHandlerMethod(entity, dbContextName, dependencies) is { } createMethods)
            methods.AddRange(createMethods);
        foreach (var action in actions) {
            if (BuildActionHandlerMethod(entity, action, dbContextName, dependencies) is { } actionMethods)
                methods.AddRange(actionMethods);
            if (Refusal is not null)
                return null;
            if ((GetStorageEntity(entity).IsRoot || GetAggregateParent(entity) is null)
                && Exposed(entity) && ActionExposed(entity.Name, action.Name)) {
                if (BuildActionHandlerMethod(entity, action, dbContextName, dependencies,
                        methodNameOverride: ActionRouteMethodName(entity, action.Name), routeOrder: true) is { } routeMethods)
                    methods.AddRange(routeMethods);
                if (Refusal is not null)
                    return null;
            }
        }
        var compositeKey = DeclaredCompositeKey(entity);
        if (compositeKey is { Count: > 1 }) {
            foreach (var action in actions) {
                if (BuildActionHandlerMethod(entity, action, dbContextName, dependencies, compositeKey,
                        $"{DomainTypeMapping.ToPascalCase(action.Name)}ByKeyAsync") is { } keyMethods)
                    methods.AddRange(keyMethods);
                if (Refusal is not null)
                    return null;
            }
        }
        foreach (var entry in subscriptionEntries) {
            if (BuildSubscriptionHandlerMethod(entity, entry, dependencies) is { } subscriptionMethods)
                methods.AddRange(subscriptionMethods);
            if (Refusal is not null)
                return null;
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

    private IReadOnlyList<MethodDefinitionNode>? BuildCreateHandlerMethod(Entity entity, string dbContextName,
        IReadOnlyDictionary<string, ContractDependency> dependencies) {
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
        var callArgs = BuildCreateCallArgs(entity, Scalar, Link, passAllScalars: true, dependencies)
            .Select(arg => arg is Variable { Name: "db" } ? (Node)Db : arg)
            .ToList();
        var resultVar = new Variable("result");
        var failureVar = new Variable("failure");
        var resultType = new NamedTypeReference("DomainResult", "Poly.Runtime",
            TypeArguments: [new NamedTypeReference(entity.Name)]);
        var locals = new List<Node>();
        var nodes = new List<Node>();
        if (DomainModuleLowering.EntityCreateDispatchesSubscriptionHook(_domain, entity))
            nodes.Add(new Invoke(new Member(Db, "DisableMintedIdRetry")));
        var createReads = plan.EntityRefs.Count == 0 ? null : ReadsOfCreate(entity);
        var createLoadPlan = plan.EntityRefs.Count == 0 ? null : QueryLoadPlans.FindCreatePlan(entity.Name);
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
                    BuildCreateEntityRefLoad(entityRef, createLoadPlan!))));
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
                nodes.Add(new Assignment(localVar, BuildCreateEntityRefLoad(entityRef, createLoadPlan!)));
                nodes.Add(new IfStatement(
                    new Equal(localVar, new Constant(null!)),
                    new Block([FailureReturn(resultType, "MissingTarget",
                        new Constant($"{entityRef.Target.Name} not found."),
                        new Constant($"{entityRef.Target.Name}.{entityRef.Key.Name}"))])));
            }
        }
        var createMoves = MovesOfCreate(entity);
        var createCapturedTargets = CapturedCreatedTargets(entity, createMoves);
        var createSubscriptionDrains = SameDomainSubscriptionDrains(createMoves);
        nodes.AddRange(RestoreSubscribersCall(createMoves, new Variable("ct")));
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
        if (createCapturedTargets.Count > 0) {
            var createCreatedItems = new Variable("__createdItems");
            locals.Add(createCreatedItems);
            nodes.Add(new Assignment(createCreatedItems,
                new Invoke(new Member(new Member(resultVar, "Value"), "__TakeCreated"))));
            nodes.AddRange(AttachCapturedCreated(createCreatedItems, createCapturedTargets));
        }
        if (createSubscriptionDrains is not null) {
            var createSubscriptionCreated = new Variable("__subscriptionCreated");
            locals.Add(createSubscriptionCreated);
            nodes.AddRange(TakeSubscriptionCreated(createSubscriptionCreated, createSubscriptionDrains));
            nodes.AddRange(AttachCapturedCreated(createSubscriptionCreated, createSubscriptionDrains.Targets, "__subscription"));
        }
        Node keyExpr = key.Property is { } keyProp
            ? PropertyValueRead(keyProp, new Member(resultVar, "Value"))
            : new Member(resultVar, "Value");
        nodes.Add(new Assignment(failureVar, SharedSaveCall(entity, keyExpr, new Variable("ct"))));
        nodes.Add(new Return(new Conditional(
            new Equal(failureVar, new Constant(null!)),
            resultVar,
            new Invoke(new Member(resultType, "Failure"), failureVar))));
        List<Node> bodyLocals = [.. locals, resultVar, failureVar];
        if (DomainModuleLowering.EntityCreateDispatchesSubscriptionHook(_domain, entity)) {
            var lambda = new Lambda([], new Block(nodes, bodyLocals)) { IsAsync = true };
            var call = new Invoke(
                new Member(new NamedTypeReference("PolyRuntimeStorage", "Poly.Runtime"), "RunCommitGroupTransactionAsync"),
                [Db, lambda, new Variable("ct")]) {
                TypeArguments = [new NamedTypeReference(entity.Name)],
            };
            return WithTracing(
                new MethodDefinitionNode(
                    CreateHandlerMethodName(entity),
                    new NamedTypeReference(TaskTypeName, TypeArguments: [resultType]),
                    parameters,
                    new Block([new Return(ConfiguredAwait(call))]),
                    IsAsync: true),
                "TraceActionAsync", _domain.Name, entity.Name, "Create");
        }
        return WithTracing(
            new MethodDefinitionNode(
                CreateHandlerMethodName(entity),
                new NamedTypeReference(TaskTypeName, TypeArguments: [resultType]),
                parameters,
                CrossDomainReadScope(new Block(nodes, bodyLocals), CrossDomainPlan.MethodReadsCached(entity.Name, "Create")),
                IsAsync: true),
            "TraceActionAsync", _domain.Name, entity.Name, "Create");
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
                if (ContractInterfaceName(parameter.TypeReference) is { } interfaceName
                    && IsContractInterface(interfaceName))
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

    private Node BuildCreateEntityRefLoad(CreateEntityRefParameter entityRef, QueryLoadReadPlan loadPlan) {
        var rootPlan = loadPlan.FindRoot(entityRef.SlotParameterName)
            ?? new QueryLoadRootPlan(entityRef.SlotParameterName, entityRef.Target.Name, [],
                new QueryLoadEstimates(0, 1, 1, 1, 1, 1, [], []), QueryLoadShape.Single,
                QueryLoadSplitReason.None, null, false);
        var query = BuildLoadedQuery(DbMember(Pluralizer.Pluralize(entityRef.Target.Name)), rootPlan);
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
        ActionEntryValidationShape plan, bool entry, bool client, bool referencesResolved,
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
        var validationMethodName = ActionEntryPlan.ValidationMethodName(action.Name);
        nodes.Add(new Assignment(failure, EntityInvocation(
            entity.Name, validationMethodName, new NamedTypeReference(entity.Name), arguments, new Variable("ct"))));
        nodes.Add(new IfStatement(
            new NotEqual(failure, new Constant(null!)),
            new Block([new Return(new Invoke(new Member(returnType, "Failure"), failure))])));
    }

    private IReadOnlyList<MethodDefinitionNode>? BuildActionHandlerMethod(Entity entity, BehaviorAction action, string dbContextName,
        IReadOnlyDictionary<string, ContractDependency> dependencies,
        IReadOnlyList<Property>? declaredKey = null, string? methodNameOverride = null, bool routeOrder = false) {
        var detachedReturn = PlanDetachedCreateReturn(entity, action);
        if (Refusal is not null)
            return null;
        var store = GetStorageEntity(entity);
        var key = RouteKeyFor(store);
        var takenNames = new HashSet<string>(StringComparer.Ordinal) { "ct" };
        foreach (var actionParameter in action.Parameters)
            takenNames.Add(actionParameter.Name);
        var moduleParameters = ModuleMethod(entity, action.Name)?.Parameters ?? [];
        var actorSeams = new List<string>();
        string? firstSeam = null;
        foreach (var moduleParameter in moduleParameters) {
            if (IsPrincipalSeam(moduleParameter)) {
                firstSeam ??= moduleParameter.Name;
                continue;
            }
            if (TryActorSeam(moduleParameter, out var seamActor)) {
                firstSeam ??= moduleParameter.Name;
                if (!actorSeams.Contains(seamActor, StringComparer.Ordinal))
                    actorSeams.Add(seamActor);
            }
        }
        var needsPrincipal = firstSeam is not null;
        var actorUpsertSeams = actorSeams
            .Where(actorName => ActionStampsActorNavigation(entity, action, actorName))
            .ToList();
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
        string? principalParamName = null;
        if (needsPrincipal) {
            principalParamName = "principal";
            for (var suffix = 2; !takenNames.Add(principalParamName); suffix++)
                principalParamName = "principal" + suffix;
            parameters.Add(new Parameter(principalParamName,
                new OptionalTypeReference(new NamedTypeReference("Principal", "Poly.Runtime")),
                new Constant(null!)));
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
        if (DomainModuleLowering.ActionDispatchesSubscriptionHook(_domain, entity, action.Name)) {
            nodes.Add(new Invoke(new Member(Db, "DisableMintedIdRetry")));
        }
        var entityVar = new Variable("entity");
        var crossMutates = MayMutateAcrossDomain(entity.Name, action.Name);
        var sharesTransaction = DomainModuleLowering.ActionDispatchesSubscriptionHook(_domain, entity, action.Name)
            || crossMutates
            || actorUpsertSeams.Count > 0;
        var actionNodes = new List<Node>();
        var actionLocals = new List<Node>();
        var readsCrossDomainCache = false;
        IReadOnlyList<MethodDefinitionNode> FinishAction() {
            if (sharesTransaction) {
                var lambda = new Lambda([], new Block(actionNodes, actionLocals)) { IsAsync = true };
                var call = new Invoke(
                    new Member(new NamedTypeReference("PolyRuntimeStorage", "Poly.Runtime"), "RunCommitGroupTransactionAsync"),
                    [Db, lambda, new Variable("ct")]);
                if (!(action.IsVoid || action.ResultTypeName is null))
                    call = call with { TypeArguments = [HandlerParameterType(action.ResultTypeName!)] };
                nodes.Add(new Return(ConfiguredAwait(call)));
            }
            else {
                nodes.AddRange(actionNodes);
            }
            return WithTracing(
                DefineHandler(CrossDomainReadScope(new Block(nodes, locals), readsCrossDomainCache)),
                "TraceActionAsync", _domain.Name, entity.Name, action.Name);
        }

        var guardPlan = FindActionGuardPlan(entity, action);
        var actionDefinition = guardPlan?.Definition;
        var validationPlan = actionDefinition is null
            ? null
            : guardPlan!.EntryPlan.Validation(guardPlan.HasStageGate);
        if (validationPlan is { HasPrimaryMethod: false })
            validationPlan = null;
        var validationParameters = validationPlan is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : validationPlan.ParameterNames.ToHashSet(StringComparer.Ordinal);
        var loadPlan = actionDefinition is not null
            ? QueryLoadPlans.FindActionPlan(entity, actionDefinition)
            : QueryLoadPlans.FindActionPlan(entity.Name, action.Name);
        if (loadPlan is null)
            throw new InvalidOperationException(
                $"QueryLoadPlanMetadata has no plan for action '{entity.Name}.{action.Name}'.");
        var guardUsedNames = actionDefinition is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : GuardLocalNames(actionDefinition, keyParamNames);
        var guardRender = BuildGuardRenderContext(loadPlan.NormalizedDateTimes, guardUsedNames);
        var factPlan = actionDefinition is null ? null : PlanHandlerFacts(entity, action, loadPlan, guardRender);
        var selectedPlan = factPlan is not null ? loadPlan : loadPlan.LoadedRowsFallback ?? loadPlan;
        var reads = ActionReads.FromPlan(selectedPlan.Reads);
        var thisReads = reads.Roots.FirstOrDefault(root => root.Name == "this")?.Children ?? [];
        // A body that loads every collection a fact reads gets nothing from a subquery: the entity method computes
        // those aggregates over the rows it loads.
        if (factPlan is not null
            && factPlan.Facts.All(fact => thisReads.Any(node => string.Equals(node.Navigation, fact.Navigation, StringComparison.Ordinal)))) {
            factPlan = null;
            selectedPlan = loadPlan.LoadedRowsFallback ?? loadPlan;
            reads = ActionReads.FromPlan(selectedPlan.Reads);
            thisReads = reads.Roots.FirstOrDefault(root => root.Name == "this")?.Children ?? [];
        }
        if (selectedPlan.HasGuardCollectionPlan || factPlan is not null)
            _handlersNeedLinq = true;
        var renderedIncludes = new List<RenderedGuardInclude>();
        foreach (var include in selectedPlan.CollectionIncludes) {
            var itemName = AllocateGuardItemName(guardUsedNames);
            renderedIncludes.Add(new RenderedGuardInclude(
                include.Navigation,
                itemName,
                include.Predicate is null ? null : guardRender.Render(include.Predicate, itemName),
                include.TakeBound is null ? null : guardRender.Render(include.TakeBound)));
        }
        var normalizedGuardDateTimes = new List<QueryLoadNormalizedDateTimeParameter>();
        if (renderedIncludes.Count > 0) {
            var referenced = new HashSet<string>(StringComparer.Ordinal);
            foreach (var include in renderedIncludes) {
                CollectReferencedVariables(include.Predicate, referenced);
                CollectReferencedVariables(include.TakeBound, referenced);
            }
            foreach (var normalized in guardRender.NormalizedDateTimes)
                if (referenced.Contains(normalized.PreferredLocalName))
                    normalizedGuardDateTimes.Add(normalized);
        }
        foreach (var normalized in factPlan?.NormalizedDateTimes ?? [])
            if (!normalizedGuardDateTimes.Any(existing => string.Equals(existing.PreferredLocalName, normalized.PreferredLocalName, StringComparison.Ordinal)))
                normalizedGuardDateTimes.Add(normalized);
        var thisRootPlan = selectedPlan.FindRoot("this")
            ?? new QueryLoadRootPlan("this", entity.Name, [], selectedPlan.Estimates, QueryLoadShape.Single,
                QueryLoadSplitReason.None, null, false);
        var query = BuildLoadedQuery(DbMember(Pluralizer.Pluralize(entity.Name)), thisRootPlan, renderedIncludes,
            noTracking: IsReadOnlyBehaviorAction(entity, action));
        Node routePredicate = declaredKey is { Count: > 0 }
            ? DeclaredKeyPredicate(declaredKey, keySpecs.Select(spec => (spec.ParamName, spec.Type, spec.Property!)).ToList(), new Variable("x"))
            : RouteKeyPredicate(entity, store, key, new Variable("x"), new Variable(keyParamNames[0]));
        Node BuildEntityLoad() =>
            ConfiguredAwait(new Invoke(
                new Member(query, "SingleOrDefaultAsync"),
                new Lambda([new Parameter("x")], routePredicate),
                new Variable("ct")));
        Variable? loadedVar = null;
        void AppendValidationAndReferenceLoads(bool joinBeforeReferences) {
            // The entity method checks value-type payloads first, then required references, then its
            // other guards; the direct handler runs the same shared validation before any query so a bad
            // payload never loses to a client guard or a missing row. The route-ordered handler already
            // loaded the row first (404 beats 400 on the HTTP route), then runs this same validation.
            if (validationPlan is not null && actionDefinition is not null && validationPlan.PrimaryBeforeReferences)
                AddArgumentValidationCall(nodes, locals, takenNames, returnType, entity, actionDefinition,
                    entityRefKeyParameters, validationPlan, entry: true,
                    client: !validationPlan.SeparateClientGuards, referencesResolved: false, validationParameters);
            // Entity-reference action parameters arrive as their target's route key. Resolve each one inside
            // this DbContext, loading the navigations the action reads through it, so the domain action always
            // receives a tracked graph (a missing key is a typed MissingTarget, never a fabricated instance).
            // A handler that shares the commit-group transaction joins a joinable ambient transaction before its first
            // query, so a separate same-target connection reads the caller's uncommitted writes.
            if (joinBeforeReferences && sharesTransaction)
                nodes.Add(JoinAmbientTransactionCall());
            foreach (var entityRef in entityRefParameters) {
                var keyValue = new Variable(entityRef.KeyParameterName);
                var localVar = new Variable(entityRef.Parameter.Name);
                locals.Add(localVar);
                if (!entityRef.IsRequired) {
                    nodes.Add(new Assignment(localVar, new Conditional(
                        new Equal(keyValue, new Constant(null!)),
                        new Constant(null!),
                        BuildEntityRefLoad(entityRef, selectedPlan))));
                    nodes.Add(new IfStatement(
                        new Poly.AbstractSyntax.Nodes.And(
                            new NotEqual(keyValue, new Constant(null!)),
                            new Equal(new Variable(entityRef.Parameter.Name), new Constant(null!))),
                        new Block([FailureReturn(returnType, "MissingTarget",
                            new Constant($"{entityRef.Target.Name} not found."),
                            new Constant($"{entityRef.Target.Name}.{entityRef.Key.Name}"))])));
                }
                else {
                    nodes.Add(new Assignment(localVar, BuildEntityRefLoad(entityRef, selectedPlan)));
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
        }
        void AppendNormalizedDateTimes() {
            foreach (var normalized in normalizedGuardDateTimes) {
                var local = new Variable(normalized.PreferredLocalName);
                locals.Add(local);
                nodes.Add(new Assignment(local, new Invoke(
                    new Member(new TypeReference("Poly.Runtime.DateTimeInstant"), "ToUtc"),
                    new Variable(normalized.ParameterName))));
            }
        }
        void AppendSelfLoad(bool routeMissing) {
            Node MissingFailure() => routeMissing
                ? FailureReturnWithCode(returnType, "MissingTarget", new Constant($"{entity.Name} not found"),
                    ApiRouteTable.NotFoundCode(_domainName, entity.Name))
                : FailureReturn(returnType, "MissingTarget", new Constant($"{entity.Name} not found."),
                    new Constant(missingPath));
            if (factPlan is not null) {
                // The root and every aggregate fact in one SELECT: the root stays tracked for the save, and no child
                // row is loaded for a fact.
                loadedVar = new Variable(FreshLocal(takenNames, "loaded"));
                locals.Add(loadedVar);
                nodes.Add(new Assignment(loadedVar,
                    BuildFactProjectionLoad(query, routePredicate, AddActionLoadRecord(entity, action, factPlan), factPlan)));
                nodes.Add(new IfStatement(
                    new Equal(loadedVar, new Constant(null!)),
                    new Block([MissingFailure()])));
                locals.Add(entityVar);
                nodes.Add(new Assignment(entityVar, new Member(loadedVar, "Entity")));
            }
            else {
                locals.Add(entityVar);
                nodes.Add(new Assignment(entityVar, BuildEntityLoad()));
                nodes.Add(new IfStatement(
                    new Equal(entityVar, new Constant(null!)),
                    new Block([MissingFailure()])));
            }
        }
        void AppendRouteRequiredReferenceChecks() {
            foreach (var entityRef in entityRefParameters.Where(reference => reference.IsRequired)) {
                nodes.Add(new IfStatement(
                    new Equal(new Variable(entityRef.KeyParameterName), new Constant(null!)),
                    new Block([FailureReturnWithCode(returnType, "MissingTarget",
                        new Constant($"{entityRef.Target.Name} not found"),
                        ApiRouteTable.NotFoundCode(_domainName, entityRef.Target.Name))])));
            }
        }
        if (routeOrder) {
            if (sharesTransaction)
                nodes.Add(JoinAmbientTransactionCall());
            AppendNormalizedDateTimes();
            AppendSelfLoad(routeMissing: true);
            AppendRouteRequiredReferenceChecks();
            AppendValidationAndReferenceLoads(joinBeforeReferences: false);
        }
        else {
            AppendValidationAndReferenceLoads(joinBeforeReferences: true);
            AppendNormalizedDateTimes();
            AppendSelfLoad(routeMissing: false);
        }
        var actionMoves = MovesOfAction(entity, action.Name);
        var subscriptionDrains = SameDomainSubscriptionDrains(actionMoves);
        var restoreCall = RestoreSubscribersCall(actionMoves, new Variable("ct")).ToList();
        if (sharesTransaction)
            actionNodes.AddRange(restoreCall);
        else
            nodes.AddRange(restoreCall);

        var seamArguments = new Dictionary<string, Node>(StringComparer.Ordinal);
        if (needsPrincipal && principalParamName is not null) {
            var seamNodes = sharesTransaction ? actionNodes : nodes;
            var seamLocals = sharesTransaction ? actionLocals : locals;
            var principalVariable = new Variable(principalParamName);
            seamArguments[ActorPrincipalSeamName] = principalVariable;
            var resolutionNodes = new List<Node>();
            var actorVariables = new Dictionary<string, Variable>(StringComparer.Ordinal);
            foreach (var actorName in actorSeams) {
                var actorVariable = new Variable(FreshLocal(takenNames, "__actor_" + actorName + "Row")) {
                    DeclaredType = new OptionalTypeReference(new NamedTypeReference(actorName)),
                };
                seamLocals.Add(actorVariable);
                actorVariables[actorName] = actorVariable;
                seamArguments[ActorSeamPrefix + actorName] = actorVariable;
                AddActorResolutionStatements(
                    resolutionNodes, actorName, actorVariable, principalVariable,
                    upsert: actorUpsertSeams.Contains(actorName, StringComparer.Ordinal));
            }
            if (actorUpsertSeams.Count > 0) {
                AddActorUpsertPersistenceStatements(
                    seamNodes, seamLocals, takenNames, resolutionNodes, actorSeams,
                    actorUpsertSeams.Select(name => actorVariables[name]).ToList(),
                    principalVariable, new Variable("ct"));
            }
            else {
                seamNodes.AddRange(resolutionNodes);
            }
        }
        var invokeArgs = factPlan is not null
            ? TryBuildFactsInvokeArguments(entity, action, factPlan, actionParamNodes, loadedVar!, dependencies, seamArguments)
            : TryBuildActionInvokeArguments(entity, action, actionParamNodes, dependencies, seamArguments);
        if (invokeArgs is null)
            return null;
        var resultVar = new Variable("result");
        if (sharesTransaction)
            actionLocals.Add(resultVar);
        else
            locals.Add(resultVar);
        var entityMethodName = factPlan is not null ? factPlan.FactsMethod.Name : action.Name;
        readsCrossDomainCache = CrossDomainPlan.MethodReadsCached(entity.Name, entityMethodName);
        actionNodes.Add(new Assignment(resultVar, EntityInvocation(
            entity.Name, entityMethodName, entityVar, invokeArgs, new Variable("ct"))));
        var capturedCreatedTargets = CapturedCreatedTargets(entity, actionMoves);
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
        Variable? subscriptionCreated = null;
        if (subscriptionDrains is not null) {
            subscriptionCreated = new Variable("__subscriptionCreated");
            if (sharesTransaction)
                actionLocals.Add(subscriptionCreated);
            else
                locals.Add(subscriptionCreated);
            actionNodes.AddRange(TakeSubscriptionCreated(subscriptionCreated, subscriptionDrains));
        }
        if (IsActionReadOnly(entity, action) && !crossMutates) {
            actionNodes.Add(new Return(resultVar));
            return FinishAction();
        }
        actionNodes.Add(new IfStatement(
            new Poly.AbstractSyntax.Nodes.Not(new Member(resultVar, "IsSuccess")),
            new Block([new Return(resultVar)])));
        if (createdItems is not null)
            actionNodes.AddRange(AttachCapturedCreated(createdItems, capturedCreatedTargets));
        if (subscriptionCreated is not null)
            actionNodes.AddRange(AttachCapturedCreated(subscriptionCreated, subscriptionDrains!.Targets, "__subscription"));
        if (action.ResultTypeName is { } returnedTypeName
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
            return PropertyValueRead(property, valueExpr);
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
        var moduleParameters = ModuleMethod(entity, policyName)?.Parameters ?? [];
        var policyActorSeams = new List<string>();
        string? firstPolicySeam = null;
        foreach (var moduleParameter in moduleParameters) {
            if (IsPrincipalSeam(moduleParameter)) {
                firstPolicySeam ??= moduleParameter.Name;
                continue;
            }
            if (TryActorSeam(moduleParameter, out var seamActor)) {
                firstPolicySeam ??= moduleParameter.Name;
                if (!policyActorSeams.Contains(seamActor, StringComparer.Ordinal))
                    policyActorSeams.Add(seamActor);
            }
        }
        var needsPolicyPrincipal = firstPolicySeam is not null;
        var policyPrincipalParamName = "principal";
        if (needsPolicyPrincipal) {
            while (!takenNames.Add(policyPrincipalParamName))
                policyPrincipalParamName += "Key";
        }
        List<Parameter> parameters = [
            .. keySpecs.Select(spec => new Parameter(spec.ParamName, spec.Type)),
        ];
        if (needsPolicyPrincipal) {
            parameters.Add(new Parameter(policyPrincipalParamName,
                new OptionalTypeReference(new NamedTypeReference("Principal", "Poly.Runtime")),
                new Constant(null!)));
        }
        parameters.Add(CancellationTokenParameter());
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
        var x = new Variable("x");
        Node BuildKeyPredicate(Node row) => declaredKey is { Count: > 0 }
            ? DeclaredKeyPredicate(declaredKey, keySpecs.Select(spec => (spec.ParamName, spec.Type, spec.Property!)).ToList(), row)
            : RouteKeyPredicate(entity, store, key, row, new Variable(keyParamNames[0]));
        var policyLoadPlan = policy is not null
            ? QueryLoadPlans.FindPolicyPlan(entity, policy)
            : QueryLoadPlans.FindPolicyPlan(entity.Name, policyName);
        var isActorPolicy = _analysis.GetMetadata<ActorAuthorizationMetadata>(_domain)?.Policies.Any(candidate =>
            string.Equals(candidate.EntityName, entity.Name, StringComparison.Ordinal)
            && string.Equals(candidate.PolicyName, policyName, StringComparison.Ordinal)) == true;
        var predicate = isActorPolicy
            ? null
            : policyLoadPlan?.Predicate
                ?? (policy is null ? null : GuardSqlPlan.FindPolicyPlan(entity, policy)?.Translation.Predicate);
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
            if (policyLoadPlan is null)
                throw new InvalidOperationException(
                    $"QueryLoadPlanMetadata has no policy plan for '{entity.Name}.{policyName}'.");
            var policyRootPlan = policyLoadPlan.RootPlans.FirstOrDefault(root =>
                    string.Equals(root.Name, "this", StringComparison.Ordinal))
                ?? new QueryLoadRootPlan("this", entity.Name, [], policyLoadPlan.Estimates, QueryLoadShape.Single,
                    QueryLoadSplitReason.None, null, false);
            var query = BuildLoadedQuery(DbMember(Pluralizer.Pluralize(entity.Name)), policyRootPlan,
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
            var policySeamArguments = new Dictionary<string, Node>(StringComparer.Ordinal);
            if (needsPolicyPrincipal) {
                var policyPrincipal = new Variable(policyPrincipalParamName);
                policySeamArguments[ActorPrincipalSeamName] = policyPrincipal;
                foreach (var actorName in policyActorSeams) {
                    if (string.Equals(actorName, entity.Name, StringComparison.Ordinal) && entity.Actor is not null) {
                        policySeamArguments[ActorSeamPrefix + actorName] = entityVar;
                        continue;
                    }
                    var actorVariable = new Variable(FreshLocal(takenNames, "__actor_" + actorName + "Row")) {
                        DeclaredType = new OptionalTypeReference(new NamedTypeReference(actorName)),
                    };
                    locals.Add(actorVariable);
                    policySeamArguments[ActorSeamPrefix + actorName] = actorVariable;
                    AddActorResolutionStatements(nodes, actorName, actorVariable, policyPrincipal, upsert: false);
                }
            }
            var policyArgs = TryBuildPolicyInvokeArguments(entity, policyName, dependencies, policySeamArguments);
            var policyCall = EntityInvocation(
                entity.Name, policyName, entityVar, policyArgs, new Variable("ct"));
            nodes.Add(new Return(new Invoke(new Member(resultType, "Success"), policyCall)));
            locals.Add(entityVar);
        }

        return new MethodDefinitionNode(
            methodNameOverride ?? $"{DomainTypeMapping.ToPascalCase(policyName)}Async",
            new NamedTypeReference(TaskTypeName, TypeArguments: [resultType]),
            parameters,
            CrossDomainReadScope(new Block(nodes, locals), CrossDomainPlan.MethodReadsCached(entity.Name, policyName)),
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
            return PropertyKeyEquality(property, row, keyValue);
        var shadow = DbContextGenerator.PrimaryKeyPropertyName(entity, store);
        var propertyCall = new Invoke(
            new Member(new NamedTypeReference("Microsoft.EntityFrameworkCore.EF"), "Property"),
            row,
            new Constant(shadow)) {
            TypeArguments = [ClrTypeNode(key.ClrType)],
        };
        return new Equal(propertyCall, keyValue);
    }

    private const string ActorPrincipalSeamName = "__principal";
    private const string ActorSeamPrefix = "__actor_";
    private const string ActorNewRowMethodName = "__NewStoredRow";
    private const string ActorRefreshClaimsMethodName = "__RefreshClaims";
    private const string ActorCanCreateRowMethodName = "__CanCreateStoredRow";

    private bool ActionStampsActorNavigation(Entity entity, BehaviorAction action, string actorEntityName) {
        foreach (var definition in entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions))
            .Where(candidate => string.Equals(candidate.Name, action.Name, StringComparison.Ordinal))) {
            if (EffectsStampActor(definition.Effects, entity, actorEntityName))
                return true;
        }
        return false;
    }

    private static bool EffectsStampActor(IEnumerable<Effect> effects, Entity entity, string actorEntityName) {
        foreach (var effect in effects) {
            switch (effect) {
                case AssignEffect { Target: PropertyAccess target, Value: ActorReference }:
                    var navigation = entity.Navigations.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, target.Name, StringComparison.Ordinal));
                    if (navigation is not null
                        && navigation.Cardinality is RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne
                        && !navigation.SourceOwnsTarget
                        && string.Equals(navigation.Target.TypeName, actorEntityName, StringComparison.Ordinal))
                        return true;
                    break;
                case CompositeEffect composite:
                    if (EffectsStampActor(composite.Effects, entity, actorEntityName))
                        return true;
                    break;
                case ConditionalEffect conditional:
                    if (EffectsStampActor(conditional.ThenEffects, entity, actorEntityName)
                        || (conditional.ElseEffects is not null
                            && EffectsStampActor(conditional.ElseEffects, entity, actorEntityName)))
                        return true;
                    break;
                case ForEachEffect forEach:
                    if (EffectsStampActor(forEach.Body, entity, actorEntityName))
                        return true;
                    break;
            }
        }
        return false;
    }

    private static bool IsPrincipalSeam(Parameter parameter) =>
        string.Equals(parameter.Name, ActorPrincipalSeamName, StringComparison.Ordinal)
        || IsPrincipalType(parameter.TypeReference);

    private static bool IsPrincipalType(Node? typeReference) => typeReference switch {
        NamedTypeReference { TypeName: "Principal", Namespace: "Poly.Runtime" } => true,
        NamedTypeReference { FullName: "Poly.Runtime.Principal" } => true,
        TypeReference { TypeName: "Poly.Runtime.Principal" } => true,
        OptionalTypeReference optional => IsPrincipalType(optional.InnerType),
        _ => false,
    };

    private static bool TryActorSeam(Parameter parameter, out string actorEntityName) {
        if (parameter.Name.StartsWith(ActorSeamPrefix, StringComparison.Ordinal)
            && parameter.Name.Length > ActorSeamPrefix.Length) {
            actorEntityName = parameter.Name[ActorSeamPrefix.Length..];
            return true;
        }
        actorEntityName = "";
        return false;
    }

    /// <summary>
    /// Persists the first-use identity user and actor rows inside the action's transaction before
    /// the action runs, retrying a concurrent first-use unique violation by re-reading the winner's
    /// rows (#1959). The retry loop re-runs resolution from scratch with all pending added rows
    /// detached, so both simultaneous first requests succeed.
    /// </summary>
    private void AddActorUpsertPersistenceStatements(
        List<Node> sink, List<Node> scopeLocals, HashSet<string> takenNames,
        List<Node> resolutionNodes, IReadOnlyList<string> allActorNames,
        IReadOnlyList<Variable> upsertedActorVariables, Variable principalVariable, Variable ctVariable) {
        var attempt = new Variable(FreshLocal(takenNames, "__actorAttempt")) {
            DeclaredType = TypeReference.To(typeof(int)),
        };
        scopeLocals.Add(attempt);
        sink.Add(new Assignment(attempt, new Constant(0)));
        // identity user ensure only when an actor row was newly added
        var userVar = new Variable(FreshLocal(takenNames, "__identityUser")) {
            DeclaredType = new OptionalTypeReference(new NamedTypeReference("ApplicationUser")),
        };
        Node? needsUser = null;
        foreach (var actorVar in upsertedActorVariables) {
            Node added = new Poly.AbstractSyntax.Nodes.And(
                new NotEqual(actorVar, new Constant(null)),
                new Equal(
                    new Member(new Invoke(new Member(Db, "Entry"), actorVar), "State"),
                    new Member(new NamedTypeReference("EntityState"), "Added")));
            needsUser = needsUser is null ? added : new Poly.AbstractSyntax.Nodes.Or(needsUser, added);
        }
        if (needsUser is not null && UsesIdentityStore) {
            var principalKey = new Member(new NullForgiving(principalVariable), "Id");
            var userSet = new Invoke(new Member(Db, "Set")) { TypeArguments = [new NamedTypeReference("ApplicationUser")] };
            var x = new Variable("x");
            var lookup = ConfiguredAwait(new Invoke(
                new Member(userSet, "SingleOrDefaultAsync"),
                new Lambda([new Parameter("x")], new Equal(new Member(x, "Id"), principalKey)),
                ctVariable));
            var loginType = new NamedTypeReference("IdentityUserLogin", "Microsoft.AspNetCore.Identity",
                TypeArguments: [TypeReference.To(typeof(string))]);
            var loginVar = new Variable(FreshLocal(takenNames, "__externalLogin")) {
                DeclaredType = new OptionalTypeReference(loginType),
            };
            var loginSet = new Invoke(new Member(Db, "Set")) { TypeArguments = [loginType] };
            resolutionNodes.Add(new IfStatement(
                needsUser,
                new Block([
                    new Assignment(userVar, lookup),
                    new IfStatement(
                        new Equal(userVar, new Constant(null)),
                        new Block([
                            new Assignment(userVar, new New(new NamedTypeReference("ApplicationUser"), new NullForgiving(principalVariable))),
                            new Invoke(new Member(userSet, "Add"), new NullForgiving(userVar)),
                            new Assignment(loginVar, new New(loginType)),
                            new Assignment(new Member(new NullForgiving(loginVar), "LoginProvider"), new Constant("external")),
                            new Assignment(new Member(new NullForgiving(loginVar), "ProviderKey"), principalKey),
                            new Assignment(new Member(new NullForgiving(loginVar), "UserId"), principalKey),
                            new Invoke(new Member(loginSet, "Add"), new NullForgiving(loginVar)),
                        ])),
                ], [userVar, loginVar])));
        }
        resolutionNodes.Add(ConfiguredAwait(new Invoke(new Member(Db, "SaveChangesAsync"), ctVariable)));
        var exVariable = new Variable("__ex");
        var detachArgs = new List<Node> { Db };
        if (UsesIdentityStore) {
            detachArgs.Add(new Constant("ApplicationUser"));
            detachArgs.Add(new Constant("IdentityUserLogin`1"));
        }
        foreach (var actorName in allActorNames.Distinct(StringComparer.Ordinal))
            detachArgs.Add(new Constant(actorName));
        var catchBody = new Block([
            new Invoke(
                new Member(new NamedTypeReference("PolyRuntimeStorage", "Poly.Runtime"), "DetachPending"),
                [.. detachArgs]),
            new Assignment(attempt, new Poly.AbstractSyntax.Nodes.Add(attempt, new Constant(1))),
        ]);
        var catchClause = new CatchClause(
            new NamedTypeReference("DbUpdateException"), "__ex", catchBody) {
            Filter = new Poly.AbstractSyntax.Nodes.And(
                new Invoke(
                    new Member(new NamedTypeReference("PolyRuntimeStorage", "Poly.Runtime"), "IsUniqueViolation"),
                    exVariable),
                new LessThan(attempt, new Constant(2))),
        };
        var tryBody = new Block([.. resolutionNodes, new BreakStatement()], []);
        // locals used inside the loop body were declared in the enclosing action scope; only metrics stay inside.
        sink.Add(new WhileLoop(new Constant(true), new Block([
            new TryCatchFinally(tryBody, [catchClause]),
        ])));
    }

    /// <summary>
    /// Emits the one tracked lookup for a stored actor (#1504 D3/D5) inside the handler's unit of
    /// work: <c>db.Set&lt;Actor&gt;().SingleOrDefaultAsync(x =&gt; x.Key == principal.Id)</c>. A
    /// stamping action inserts a missing row when it can be created from the principal key and claim
    /// snapshot and refreshes an existing row's claim snapshot; a non-stamping action only resolves
    /// an existing row, matching the simulator. No Include, no lazy load, one round trip.
    /// </summary>
    private void AddActorResolutionStatements(
        List<Node> nodes, string actorEntityName, Variable actorVariable, Variable principalVariable,
        bool upsert) {
        var actorEntity = _domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, actorEntityName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Actor entity '{actorEntityName}' was not found.");
        if (actorEntity.Actor is not { } actor)
            throw new InvalidOperationException($"Entity '{actorEntityName}' is not an actor.");
        var actorType = new NamedTypeReference(actorEntityName);
        var lambdaParam = new Parameter("x");
        var predicate = new Equal(
            new Member(new Variable("x"), actor.PrincipalKeyProperty),
            new Member(principalVariable, "Id"));
        var set = new Invoke(new Member(Db, "Set")) { TypeArguments = [actorType] };
        var lookup = ConfiguredAwait(new Invoke(
            new Member(set, "SingleOrDefaultAsync"),
            new Lambda([lambdaParam], predicate),
            new Variable("ct")));
        nodes.Add(new Assignment(actorVariable, new Constant(null!)));
        if (!upsert) {
            nodes.Add(new IfStatement(
                new NotEqual(principalVariable, new Constant(null!)),
                new Block([new Assignment(actorVariable, lookup)])));
            return;
        }
        nodes.Add(new IfStatement(
            new NotEqual(principalVariable, new Constant(null!)),
            new Block([
                new Assignment(actorVariable, lookup),
                new IfStatement(
                    new Equal(actorVariable, new Constant(null!)),
                    new Block([
                        new IfStatement(
                            new Invoke(
                                new Member(new NamedTypeReference(actorEntityName), ActorCanCreateRowMethodName),
                                principalVariable),
                            new Block([
                                new Assignment(actorVariable, new Invoke(
                                    new Member(new NamedTypeReference(actorEntityName), ActorNewRowMethodName),
                                    new Member(principalVariable, "Id"), principalVariable)),
                                new Invoke(new Member(set, "Add"), actorVariable),
                            ])),
                    ]),
                    new Block([
                        new Invoke(new Member(actorVariable, ActorRefreshClaimsMethodName), principalVariable),
                    ])),
            ])));
    }

    private List<Node>? TryBuildActionInvokeArguments(
        Entity entity, BehaviorAction action, IReadOnlyList<Parameter> actionParameters,
        IReadOnlyDictionary<string, ContractDependency> dependencies,
        IReadOnlyDictionary<string, Node>? seamArguments = null) {
        var authored = new Dictionary<string, Node>(StringComparer.Ordinal);
        for (var i = 0; i < action.Parameters.Count && i < actionParameters.Count; i++)
            authored[action.Parameters[i].Name] = new Variable(actionParameters[i].Name);
        if (seamArguments is not null)
            foreach (var (name, node) in seamArguments)
                authored[name] = node;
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

    private Node BuildEntityRefLoad(EntityRefHandlerParameter entityRef, QueryLoadActionPlan loadPlan) {
        var rootPlan = loadPlan.FindRoot(entityRef.Parameter.Name)
            ?? throw new InvalidOperationException(
                $"QueryLoadPlanMetadata has no parameter load root '{entityRef.Parameter.Name}'.");
        var query = BuildLoadedQuery(DbMember(Pluralizer.Pluralize(entityRef.Target.Name)), rootPlan);
        var predicate = RouteKeyPredicate(
            entityRef.Target, entityRef.Store, entityRef.Key, new Variable("x"), new Variable(entityRef.KeyParameterName));
        return ConfiguredAwait(new Invoke(
            new Member(query, "SingleOrDefaultAsync"),
            new Lambda([new Parameter("x")], predicate),
            new Variable("ct")));
    }

    private sealed record ContractDependency(string InterfaceName, string ParameterName, string FieldName, bool Required);

    private Node DeclaredKeyPredicate(
        IReadOnlyList<Property> keyProperties, IReadOnlyList<(string ParamName, Node Type, Property Property)> specs, Node row) {
        Node? predicate = null;
        for (var i = 0; i < keyProperties.Count; i++) {
            var equal = PropertyKeyEquality(keyProperties[i], row, new Variable(specs[i].ParamName));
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
                    || IsStoragePortType(parameter.TypeReference)
                    || IsPrincipalSeam(parameter)
                    || TryActorSeam(parameter, out _))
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
                    CrossDomainPlan.IsAccessInterface(interfaceName));
            }
        }
        return result;
    }

    private List<Node> TryBuildPolicyInvokeArguments(
        Entity entity, string policyName, IReadOnlyDictionary<string, ContractDependency> dependencies,
        IReadOnlyDictionary<string, Node>? seamArguments = null) {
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
            if (IsPrincipalSeam(parameter)) {
                arguments.Add(seamArguments is not null && seamArguments.TryGetValue(ActorPrincipalSeamName, out var principal)
                    ? principal
                    : new Constant(null!));
                continue;
            }
            if (TryActorSeam(parameter, out var actorEntityName)) {
                arguments.Add(seamArguments is not null
                    && seamArguments.TryGetValue(ActorSeamPrefix + actorEntityName, out var actor)
                        ? actor
                        : new Constant(null!));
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
        || RuntimeAnalysisCache.Session(_domain).Options.SubscriptionHooks.Any(hook =>
            string.Equals(SubscriptionHookFacts.InterfaceName(hook), name, StringComparison.Ordinal));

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

    private sealed record RenderedGuardInclude(string Navigation, string ItemName, Node? Predicate, Node? TakeBound);

    private static StorageNavigation? FindStorageNavigation(StorageEntity? store, string navigation) {
        if (store is null)
            return null;
        return store.CollectionNavigations.Concat(store.ReferenceNavigations)
            .FirstOrDefault(candidate => string.Equals(candidate.PropertyName, navigation, StringComparison.Ordinal));
    }

    /// <summary>
    /// Renders the EF query from the analysis-published load plan: include paths and split choice
    /// come from the plan; Product only substitutes rendered guard predicates and item locals.
    /// </summary>
    private Node BuildLoadedQuery(
        Node source,
        QueryLoadRootPlan plan,
        IReadOnlyList<RenderedGuardInclude>? guardIncludes = null,
        bool noTracking = false) {
        var includes = guardIncludes ?? [];
        if (plan.IncludePaths.Count == 0 && includes.Count == 0) {
            return noTracking && !plan.HasInversePair
                ? new Invoke(new Member(source, "AsNoTracking"))
                : source;
        }
        var query = source;
        foreach (var path in plan.IncludePaths) {
            Node current = query;
            for (var i = 0; i < path.Steps.Count; i++) {
                var step = path.Steps[i];
                var lambdaParam = new Parameter("x");
                Node receiver = new Variable("x");
                if (step.NullForgiving)
                    receiver = new NullForgiving(receiver);
                var body = new Member(receiver, step.Navigation);
                var lambda = new Lambda([lambdaParam], body);
                current = new Invoke(
                    new Member(current, i == 0 ? "Include" : "ThenInclude"),
                    lambda);
            }
            query = current;
        }
        foreach (var include in includes) {
            var includeNav = FindStorageNavigation(_storageLookup.GetValueOrDefault(plan.Entity), include.Navigation);
            if (includeNav is { IsEmitted: false })
                continue;
            var lambdaParam = new Parameter("x");
            Node body = new Member(new Variable("x"), include.Navigation);
            if (include.Predicate is not null) {
                var predicate = new Lambda([new Parameter(include.ItemName)], include.Predicate);
                body = new Invoke(new Member(body, "Where"), predicate);
            }
            if (include.TakeBound is not null)
                body = new Invoke(new Member(body, "Take"), include.TakeBound);
            query = new Invoke(
                new Member(query, "Include"),
                new Lambda([lambdaParam], body));
        }
        if (plan.Shape == QueryLoadShape.Split)
            query = new Invoke(new Member(query, "AsSplitQuery"));
        else if (plan.Estimates.CollectionBranchCount >= 2)
            query = new Invoke(new Member(query, "AsSingleQuery"));
        if (noTracking && !plan.HasInversePair)
            query = new Invoke(new Member(query, "AsNoTracking"));
        return query;
    }

    private Node FailureReturnExpression(string kind, Node message, Node? elementPath = null) {
        var path = elementPath is Constant { Value: string text } ? text : null;
        var code = FailureCodes.Element(_domainName, path, kind);
        return new Invoke(
            new Member(new NamedTypeReference("DomainFailure", "Poly.Runtime"), kind),
            [message, elementPath ?? new Constant(null!), new Constant(null!), new Constant(code)]);
    }

    private Node FailureReturn(Node returnType, string kind, Node message, Node? elementPath = null) =>
        new Return(new Invoke(new Member(returnType, "Failure"),
            FailureReturnExpression(kind, message, elementPath)));

    private Node FailureReturnWithCode(Node returnType, string kind, Node message, string code, Node? elementPath = null) =>
        new Return(new Invoke(new Member(returnType, "Failure"),
            new Invoke(new Member(new NamedTypeReference("DomainFailure", "Poly.Runtime"), kind),
                [message, elementPath ?? new Constant(null!), new Constant(null!), new Constant(code)])));

    private sealed record UniqueColumnCandidate(
        string Entity, string Column, string Table, string DbColumn, string Violation);

    private sealed record UniqueIndexCandidate(
        string Table, string[] KeyColumns, string ElementPath, string Violation);

    private sealed record MintedColumnCandidate(
        string Entity, string Table, string DbColumn, string Property, string Prefix, string Form);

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
                    prefixed?.Prefix ?? "",
                    prefixed is not null ? "prefixed" : "guid"));
            }
        }
        return result;
    }

    private IReadOnlyList<UniqueIndexCandidate> AllUniqueIndexes() {
        var result = new List<UniqueIndexCandidate>();
        static UniqueIndexCandidate Candidate(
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
            columnElements.Add(new CollectionElement(new Constant(
                FailureCodes.At(_domain.Name, $"{column.Entity}.{column.Column}", FailureKind.Unique))));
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
            indexElements.Add(new CollectionElement(new Constant(
                FailureCodes.At(_domain.Name, index.ElementPath, FailureKind.Unique))));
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
            mintedElements.Add(new CollectionElement(new Constant(entry.Prefix)));
            mintedElements.Add(new CollectionElement(new Constant(entry.Form)));
        }
        var fields = new List<FieldDefinitionNode> { uniqueColumnsField, uniqueIndexesField };
        if (minted.Count > 0) {
            fields.Add(new FieldDefinitionNode(
                "MintedColumns",
                new TypeReference("string[]"),
                DefaultValue: new CollectionExpression(mintedElements),
                IsStatic: true,
                IsReadOnly: true,
                AccessModifier: Poly.Introspection.AccessModifier.Private));
        }

        var methods = new List<MethodDefinitionNode>();
        methods.AddRange(BuildSharedSaveMethods(stringType, failureType, minted.Count > 0));
        methods.Add(BuildSharedSaveSyncMethod(stringType, failureType, minted.Count > 0));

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

    private IReadOnlyList<MethodDefinitionNode> BuildSharedSaveMethods(Node stringType, Node failureType, bool hasMintedColumns) {
        var db = new NamedTypeReference("DbContext");
        var dbVar = new Parameter("db", db);
        var entityParam = new Parameter("entity", stringType);
        var keyParam = new Parameter("key", new OptionalTypeReference(TypeReference.To(typeof(object))));
        var ctParam = new Parameter("ct", new NamedTypeReference("CancellationToken"));
        var taskType = new NamedTypeReference("Task", TypeArguments: [failureType]);
        var args = new List<Node> {
            new Variable("db"), new Variable("entity"), new Variable("key"), new Variable("ct"),
            new Variable("UniqueColumns"), new Variable("UniqueIndexes"),
        };
        if (hasMintedColumns)
            args.Add(new Variable("MintedColumns"));
        var core = new MethodDefinitionNode(
            "SaveAsyncCore",
            taskType,
            [dbVar, entityParam, keyParam, ctParam],
            new Block([
                new Return(new Invoke(
                    new Member(new NamedTypeReference("PolyRuntimeStorage", "Poly.Runtime"), "SaveAsync"), [.. args])),
            ]),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
        Invoke CoreCall() => new(
            new Member(new NamedTypeReference(HandlerSupportName()), "SaveAsyncCore"),
            new Variable("db"), new Variable("entity"), new Variable("key"), new Variable("ct"));
        var wrapper = new MethodDefinitionNode(
            "SaveAsync",
            taskType,
            [dbVar, entityParam, keyParam, ctParam],
            new Block([
                new Return(new Conditional(
                    new Invoke(new Member(new NamedTypeReference("PolyRuntimeTracing", "Poly.Runtime"), "IsEnabled")),
                    new Invoke(
                        new Member(new NamedTypeReference("PolyRuntimeTracing", "Poly.Runtime"), "TraceCommitAsync"),
                        new Constant(_domain.Name),
                        new Variable("entity"),
                        new Variable("ct"),
                        new Lambda([], CoreCall())),
                    CoreCall())),
            ]),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Internal) {
            Attributes = [AggressiveInliningAttribute()],
        };
        return [wrapper, core];
    }

    private MethodDefinitionNode BuildSharedSaveSyncMethod(Node stringType, Node failureType, bool hasMintedColumns) {
        var db = new NamedTypeReference("DbContext");
        var dbVar = new Parameter("db", db);
        var entityParam = new Parameter("entity", stringType);
        var keyParam = new Parameter("key", new OptionalTypeReference(TypeReference.To(typeof(object))));
        var args = new List<Node> {
            new Variable("db"), new Variable("entity"), new Variable("key"),
            new Variable("UniqueColumns"), new Variable("UniqueIndexes"),
        };
        if (hasMintedColumns)
            args.Add(new Variable("MintedColumns"));
        var call = new Invoke(
            new Member(new NamedTypeReference("PolyRuntimeStorage", "Poly.Runtime"), "Save"), [.. args]);
        var startCall = new Invoke(
            new Member(new NamedTypeReference("PolyRuntimeTracing", "Poly.Runtime"), "StartCommit"),
            new Constant(_domain.Name), new Variable("entity"));
        return new MethodDefinitionNode(
            "Save",
            failureType,
            [dbVar, entityParam, keyParam],
            new Block([
                new UsingStatement(
                    new Assignment(new Variable("activity"), startCall),
                    new Block([new Return(new Invoke(new Member(new Variable("activity"), "Complete"), [call]))]),
                    IsDeclaration: true),
            ]),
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
        if (EntityActionSubscriptionWrites(entity, actionName))
            return true;
        foreach (var definition in definitions) {
            if (EffectsMutate(entity, definition.Effects, binders, visiting))
                return true;
        }
        return false;
    }

    private bool EntityActionSubscriptionWrites(Entity entity, string actionName) =>
        DomainModuleLowering.ActionDispatchesSubscriptionHook(_domain, entity, actionName);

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

    /// <summary>Collects the created children recorded on every tracked consumer row that an
    /// in-process subscription handler could have touched.</summary>
    private List<Node> TakeSubscriptionCreated(Variable createdItems, SameDomainSubscriptionDrainPlan plan) {
        var nodes = new List<Node> {
            new Assignment(createdItems, new New(new NamedTypeReference(
                "System.Collections.Generic.List",
                TypeArguments: [new NamedTypeReference("System.Object")]))),
        };
        for (var index = 0; index < plan.Consumers.Count; index++) {
            var consumer = plan.Consumers[index];
            var entryVar = new Variable($"__subscriptionEntry{index}");
            var entries = new Invoke(new Member(new Member(Db, "ChangeTracker"), "Entries")) {
                TypeArguments = [new TypeReference(VisibleType(consumer.Name))],
            };
            nodes.Add(new ForEachLoop(entryVar, entries, new Block([
                new Invoke(new Member(createdItems, "AddRange"),
                    new Invoke(new Member(new Member(entryVar, "Entity"), "__TakeCreated"))),
            ])));
        }
        return nodes;
    }

    /// <summary>Attaches each entity recorded by <c>__TakeCreated</c> to its DbSet when EF has not
    /// already tracked it.</summary>
    private static List<Node> AttachCapturedCreated(Variable createdItems, IReadOnlyList<Entity> targets,
        string prefix = "__created") {
        var result = new List<Node>();
        if (targets.Count == 0)
            return result;
        var createdItem = new Variable(prefix + "Item");
        var loopBody = new List<Node>();
        for (var index = 0; index < targets.Count; index++) {
            var target = targets[index];
            var item = new Variable($"{prefix}{index}");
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
        result.Add(new ForEachLoop(createdItem, createdItems, new Block(loopBody)));
        return result;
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