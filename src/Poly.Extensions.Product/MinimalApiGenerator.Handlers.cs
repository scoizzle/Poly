using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Extensions.Storage;
using Poly.Extensions.CSharp;
using Poly.Interpretation;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (Handlers) — per-aggregate *Actions and *Queries services with direct
// constructor-injected DbContext, explicit per-action loading, and one standard EF unit of work.
public sealed partial class MinimalApiGenerator {
    private bool _handlersNeedLinq;

    /// <summary>The single generated handler file for a persistent domain, or null when the
    /// domain exposes neither actions, creates, nor policies.</summary>
    internal CompilationUnitNode? GenerateHandlersCompilationUnit(string dbContextName) {
        var types = new List<TypeDefinitionNode>();
        foreach (var entity in _entities) {
            var actions = GetBehaviorActions(entity)
                .GroupBy(action => action.Name, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList();
            var createsDirectly = CreatesDirectHandy(entity);
            if ((actions.Count > 0 || createsDirectly) && BuildActionsType(entity, actions, dbContextName, createsDirectly) is { } actionsType)
                types.Add(actionsType);
            var policies = PolicyNamesOf(entity);
            if (policies.Count > 0)
                types.Add(BuildQueriesType(entity, policies, dbContextName));
        }
        if (types.Count == 0)
            return null;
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
                .Select(group => group.First())
                .ToList();
            if (actions.Count > 0 || CreatesDirectHandy(entity))
                names.Add($"{entity.Name}Actions");
            if (PolicyNamesOf(entity).Count > 0)
                names.Add($"{entity.Name}Queries");
        }
        return names;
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
        foreach (var action in actions) {
            if (BuildActionHandlerMethod(entity, action, dbContextName) is { } method)
                methods.Add(method);
        }
        if (methods.Count == 0)
            return null;
        var uniqueColumns = UniqueColumnsOf(entity, actions);
        if (uniqueColumns.Count > 0) {
            methods.Add(BuildUniqueFailureMethod(uniqueColumns));
            methods.Add(BuildIsUniqueViolationMethod());
            methods.Add(BuildSaveMethod(withUnique: true));
        }
        else {
            methods.Add(BuildSaveMethod(withUnique: false));
        }
        return HandlerType($"{entity.Name}Actions", dbContextName, methods);
    }

    private TypeDefinitionNode BuildQueriesType(Entity entity, IReadOnlyList<string> policies, string dbContextName) {
        var methods = new List<MethodDefinitionNode>();
        foreach (var policy in policies)
            methods.Add(BuildPolicyQueryMethod(entity, policy));
        return HandlerType($"{entity.Name}Queries", dbContextName, methods);
    }

    private static TypeDefinitionNode HandlerType(string name, string dbContextName, List<MethodDefinitionNode> methods) {
        var dbType = new NamedTypeReference(dbContextName);
        var dbParam = new Parameter("db", dbType);
        var dbField = new Variable("_db");
        return new TypeDefinitionNode(
            name,
            Constructors: [
                new ConstructorDefinitionNode(
                    Parameters: [dbParam],
                    Body: new Block([new Assignment(dbField, dbParam)]))
            ],
            Fields: [
                new FieldDefinitionNode("_db", dbType, IsReadOnly: true, AccessModifier: Poly.Introspection.AccessModifier.Private)
            ],
            Methods: methods,
            AccessModifier: Poly.Introspection.AccessModifier.Internal) {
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
        var handlerParams = CreateHandlerParameters(entity);
        var parameters = new List<Parameter>(handlerParams) { CancellationTokenParameter() };
        var byName = handlerParams.ToDictionary(p => p.Name, StringComparer.Ordinal);
        string ParamName(string slotName) {
            var camel = DomainTypeMapping.ToCamelCase(slotName);
            if (byName.ContainsKey(camel))
                return camel;
            return byName.Keys.FirstOrDefault(name => string.Equals(name, camel, StringComparison.OrdinalIgnoreCase)) ?? camel;
        }
        Node Scalar(Property prop) => new Variable(ParamName(prop.Name));
        Node Link(CreateSlot slot) => new Variable(ParamName(slot.Name));
        var callArgs = BuildCreateCallArgs(entity, Scalar, Link, passAllScalars: true)
            .Select(arg => arg is Variable { Name: "db" } ? (Node)Db : arg)
            .ToList();
        var resultVar = new Variable("result");
        var failureVar = new Variable("failure");
        var resultType = new NamedTypeReference("DomainResult", "Poly.Runtime",
            TypeArguments: [new NamedTypeReference(entity.Name)]);
        var nodes = new List<Node>();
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
        nodes.Add(new Assignment(failureVar, ConfiguredAwait(new Invoke(
            new Variable("SaveAsync"),
            new Constant(entity.Name), keyExpr, new Variable("ct")))));
        nodes.Add(new Return(new Conditional(
            new Equal(failureVar, new Constant(null!)),
            resultVar,
            new Invoke(new Member(resultType, "Failure"), failureVar))));
        return new MethodDefinitionNode(
            CreateHandlerMethodName(entity),
            new NamedTypeReference(TaskTypeName, TypeArguments: [resultType]),
            parameters,
            new Block(nodes, [resultVar, failureVar]),
            IsAsync: true);
    }

    private string CreateHandlerMethodName(Entity entity) =>
        GetBehaviorActions(entity).Any(a => string.Equals(a.Name, "Create", StringComparison.Ordinal))
            ? $"Create{entity.Name}Async"
            : "CreateAsync";

    private IReadOnlyList<Parameter> CreateHandlerParameters(Entity entity) {
        var method = ModuleMethod(entity, "Create");
        if (method?.Parameters is { Count: > 0 } parameters) {
            return [.. parameters
                .Where(p => !string.Equals(p.Name, "db", StringComparison.Ordinal) && !IsStoragePortType(p.TypeReference))
                .Select(p => new Parameter(p.Name, p.TypeReference))];
        }
        var result = new List<Parameter>();
        foreach (var slot in GetCreateSlots(entity)) {
            if (slot.Kind is CreateSlotKind.Generated or CreateSlotKind.ActionInitialized)
                continue;
            var name = DomainTypeMapping.ToCamelCase(slot.Name);
            if (slot.Shape == CreateSlotShape.Scalar) {
                var clr = GetClrTypeName(slot.Type.TypeName);
                var requiredValue = slot.Kind == CreateSlotKind.Required && clr is not ("string" or "byte[]");
                result.Add(new Parameter(name, requiredValue ? ClrTypeNode(clr) : NullableClrTypeNode(clr)));
            }
            else if (slot.Shape == CreateSlotShape.Reference) {
                result.Add(new Parameter(name, new OptionalTypeReference(new NamedTypeReference(slot.Type.TypeName))));
            }
        }
        return result;
    }

    private MethodDefinitionNode? BuildActionHandlerMethod(Entity entity, BehaviorAction action, string dbContextName) {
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
        foreach (var parameter in action.Parameters) {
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

        var locals = new List<Node>();
        var nodes = new List<Node>();
        var entityVar = new Variable("entity");
        locals.Add(entityVar);

        var reads = ReadsOf(entity, action);
        var thisReads = reads.Roots.FirstOrDefault(root => root.Name == "this")?.Children ?? [];
        var query = BuildLoadedQuery(DbMember(Pluralizer.Pluralize(entity.Name)), thisReads);
        var keyParam = new Variable(keyParamName);
        var predicate = RouteKeyPredicate(entity, store, key, new Variable("x"), keyParam);
        var load = new Await(new Invoke(
            new Member(new Invoke(
                new Member(query, "SingleOrDefaultAsync"),
                new Lambda([new Parameter("x")], predicate),
                new Variable("ct")), "ConfigureAwait"),
            new Constant(false)));
        nodes.Add(new Assignment(entityVar, load));
        nodes.Add(new IfStatement(
            new Equal(entityVar, new Constant(null!)),
            new Block([FailureReturn(returnType, "MissingTarget",
                new Constant($"{entity.Name} not found."),
                new Constant($"{entity.Name}.{key.Name}"))])));
        nodes.AddRange(RestoreSubscribersCall(MovesOfAction(entity, action.Name)));

        if (TryBuildActionInvokeArguments(entity, action, actionParamNodes) is not { } invokeArgs)
            return null;
        var resultVar = new Variable("result");
        locals.Add(resultVar);
        nodes.Add(new Assignment(resultVar, new Invoke(
            new Member(entityVar, action.Name), [.. invokeArgs])));
        nodes.Add(new IfStatement(
            new Poly.AbstractSyntax.Nodes.Not(new Member(resultVar, "IsSuccess")),
            new Block([new Return(resultVar)])));

        if (!DomainAccess.WorkspaceDomainApi(_domain) && ActionNeedsRootBump(entity, action)) {
            nodes.Add(new Assignment(
                new Member(new Invoke(DbMember("Entry"), entityVar), "State"),
                new Member(new NamedTypeReference("EntityState"), "Modified")));
        }

        var failureVar = new Variable("failure");
        locals.Add(failureVar);
        nodes.Add(new Assignment(failureVar, ConfiguredAwait(new Invoke(
            new Variable("SaveAsync"),
            new Constant(entity.Name), keyParam, new Variable("ct")))));
        var successReturn = resultVar;
        var failureReturn = action.IsVoid || action.ResultTypeName is null
            ? new Invoke(new Member(returnType, "Failure"), failureVar)
            : new Invoke(new Member(returnType, "Failure"), failureVar);
        nodes.Add(new Return(new Conditional(
            new Equal(failureVar, new Constant(null!)),
            successReturn,
            failureReturn)));

        return new MethodDefinitionNode(
            $"{DomainTypeMapping.ToPascalCase(action.Name)}Async",
            taskType,
            parameters,
            new Block(nodes, locals),
            IsAsync: true);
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
        var reads = ReadsOfPolicy(entity, policyName);
        var thisReads = reads.Roots.FirstOrDefault(root => root.Name == "this")?.Children ?? [];
        var keyParam = new Variable(key.Name);
        var resultType = new NamedTypeReference("DomainResult", "Poly.Runtime",
            TypeArguments: [TypeReference.To(typeof(bool))]);
        var predicate = RouteKeyPredicate(entity, store, key, new Variable("x"), keyParam);
        var policy = entity.Policies
            .Concat(entity.Stages.SelectMany(stage => stage.Policies))
            .FirstOrDefault(candidate => string.Equals(candidate.Name, policyName, StringComparison.Ordinal));
        DomainExpression? quantifier = policy?.Expression is AnyExpr or NoneExpr ? policy.Expression : null;
        var useQuantifier = false;
        Node? relatedQuery = null;
        Node? quantifierPredicate = null;
        if (quantifier is not null)
            useQuantifier = TryBuildQuantifierQuery(entity, store, key, keyParam, quantifier,
                out relatedQuery, out quantifierPredicate);
        var missing = new Invoke(new Member(resultType, "Failure"),
            FailureReturnExpression("MissingTarget",
                new Constant($"{entity.Name} not found."),
                new Constant($"{entity.Name}.{key.Name}")));
        var nodes = new List<Node>();
        var locals = new List<Node>();
        if (useQuantifier) {
            _handlersNeedLinq = true;
            // Existence is an AnyAsync probe; loading the whole entity only to test null wastes hydration.
            var found = new Variable("found");
            locals.Add(found);
            var exists = ConfiguredAwait(new Invoke(
                new Member(DbMember(Pluralizer.Pluralize(entity.Name)), "AnyAsync"),
                new Lambda([new Parameter("x")], predicate),
                ct));
            nodes.Add(new Assignment(found, exists));
            nodes.Add(new IfStatement(
                new Poly.AbstractSyntax.Nodes.Not(found),
                new Block([new Return(missing)])));
            var match = new Variable("match");
            locals.Add(match);
            var matchLoad = ConfiguredAwait(new Invoke(
                new Member(relatedQuery!, "AnyAsync"),
                new Lambda([new Parameter("y")], quantifierPredicate!),
                ct));
            nodes.Add(new Assignment(match, matchLoad));
            var successValue = quantifier is NoneExpr
                ? (Node)new Poly.AbstractSyntax.Nodes.Not(match)
                : match;
            nodes.Add(new Return(new Invoke(new Member(resultType, "Success"), successValue)));
        }
        else {
            var entityVar = new Variable("entity");
            var query = BuildLoadedQuery(DbMember(Pluralizer.Pluralize(entity.Name)), thisReads);
            var load = new Await(new Invoke(
                new Member(new Invoke(
                    new Member(query, "SingleOrDefaultAsync"),
                    new Lambda([new Parameter("x")], predicate),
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

    /// <summary>
    /// Lowers a top-level <c>any</c>/<c>none</c> policy over one collection navigation to a
    /// database-side <c>AnyAsync</c> over the related set, filtered by the entity's route key.
    /// Returns false when the body cannot lower to a single predicate expression, so the caller
    /// keeps the explicit load-and-evaluate path.
    /// </summary>
    private bool TryBuildQuantifierQuery(
        Entity entity, StorageEntity store, RouteKey key, Node keyParam,
        DomainExpression quantifier, out Node? relatedQuery, out Node? predicate) {
        relatedQuery = null;
        predicate = null;
        var relationshipName = quantifier switch {
            AnyExpr any => any.RelationshipName,
            NoneExpr none => none.RelationshipName,
            _ => "",
        };
        var body = quantifier switch {
            AnyExpr any => any.Body,
            NoneExpr none => none.Body,
            _ => null,
        };
        if (body is null)
            return false;
        var relationship = _analysis.TryGetRelationship(_domain, entity.Name, relationshipName, out var resolved)
            ? resolved
            : entity.Navigations.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal));
        if (relationship is null)
            return false;
        var targetEntity = _domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, relationship.Target.TypeName, StringComparison.Ordinal));
        if (targetEntity is null)
            return false;
        var enumNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in targetEntity.Properties) {
            if (_enumLookup.ContainsKey(property.Type.TypeName))
                enumNames[property.Name] = property.Type.TypeName;
        }
        var navResolver = new Func<string, string>(name =>
            targetEntity.Navigations.Any(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal))
                ? DomainTypeMapping.ToPascalCase(name)
                : name);
        var collectionNav = new Func<string, bool>(name =>
            targetEntity.Navigations.Any(candidate =>
                string.Equals(candidate.Name, name, StringComparison.Ordinal)
                && candidate.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany));
        var propertyTypes = targetEntity.Properties.ToDictionary(
            property => property.Name, property => property.Type.TypeName, StringComparer.Ordinal);
        var context = new LoweringContext(
            new Variable("y"),
            Analysis: _analysis,
            Domain: _domain,
            EnumPropertyNames: enumNames,
            NavigationNameResolver: navResolver,
            IsCollectionNavigation: collectionNav,
            PropertyTypeResolver: name => propertyTypes.TryGetValue(name, out var typeName) ? typeName : null,
            SourceEntityName: targetEntity.Name);
        LoweredExpression lowered;
        try {
            lowered = new DomainExpressionLoweringPass(context).LowerExpression(body, new Variable("y"));
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException) {
            return false;
        }
        if (lowered.Statements.Count > 0 || lowered.Variables.Count > 0)
            return false;
        // A referenced named policy lowers to an instance method call (y.Late()) that EF Core
        // cannot translate to SQL; keep the load-and-evaluate path for that shape.
        var policyNames = targetEntity.Policies
            .Concat(targetEntity.Stages.SelectMany(stage => stage.Policies))
            .Select(candidate => candidate.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (policyNames.Count > 0 && ContainsPolicyCall(lowered.Value, policyNames))
            return false;
        var parent = new Variable("x");
        var parentPredicate = RouteKeyPredicate(entity, store, key, parent, keyParam);
        var rows = new Invoke(
            new Member(DbMember(Pluralizer.Pluralize(entity.Name)), "Where"),
            new Lambda([new Parameter("x")], parentPredicate));
        relatedQuery = new Invoke(
            new Member(rows, "SelectMany"),
            new Lambda([new Parameter("x")],
                new Member(parent, DomainTypeMapping.ToPascalCase(relationshipName))));
        predicate = lowered.Value;
        return true;
    }

    private static bool ContainsPolicyCall(Node node, IReadOnlySet<string> policyNames) {
        if (node is Invoke { Delegate: Member { MemberName: var name } } && policyNames.Contains(name))
            return true;
        foreach (var child in node.Children) {
            if (child is not null && ContainsPolicyCall(child, policyNames))
                return true;
        }
        return false;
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
        Entity entity, BehaviorAction action, IReadOnlyList<Parameter> actionParameters) {
        var authored = new Dictionary<string, Node>(StringComparer.Ordinal);
        for (var i = 0; i < action.Parameters.Count && i < actionParameters.Count; i++)
            authored[action.Parameters[i].Name] = new Variable(actionParameters[i].Name);
        var module = ModuleMethod(entity, action.Name);
        if (module?.Parameters is not { Count: > 0 } parameters)
            return action.Parameters.Select(parameter => new Variable(parameter.Name)).Cast<Node>().ToList();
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
            return null;
        }
        return arguments;
    }

    private static bool IsStoragePortType(Node? type) => type switch {
        NamedTypeReference { TypeName: "IStoragePort" or "Poly.Runtime.IStoragePort" } => true,
        TypeReference { TypeName: "IStoragePort" or "Poly.Runtime.IStoragePort" } => true,
        OptionalTypeReference optional => IsStoragePortType(optional.InnerType),
        _ => false,
    };

    private static Node BuildLoadedQuery(Node source, IReadOnlyList<ReadNode> reads) {
        var paths = new List<List<ReadNode>>();
        var collectionBranches = new HashSet<string>(StringComparer.Ordinal);
        void Walk(IReadOnlyList<ReadNode> nodes, List<ReadNode> path) {
            foreach (var node in nodes) {
                if (node.IsCollection)
                    collectionBranches.Add(path.Count + ":" + string.Join('/', path.Select(step => step.Navigation).Append(node.Navigation)));
                path.Add(node);
                if (node.Children.Count == 0)
                    paths.Add([.. path]);
                else
                    Walk(node.Children, path);
                path.RemoveAt(path.Count - 1);
            }
        }
        Walk(reads, []);
        if (paths.Count == 0)
            return source;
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
        if (collectionBranches.Count >= 2)
            query = new Invoke(new Member(query, "AsSplitQuery"));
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

    private IReadOnlyList<UniqueColumnCandidate> UniqueColumnsOf(Entity entity, IReadOnlyList<BehaviorAction> actions) {
        var result = new List<UniqueColumnCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(Entity target) {
            if (!_storageLookup.TryGetValue(target.Name, out var store))
                return;
            foreach (var column in store.Columns.Where(column => column.IsUnique)) {
                if (!seen.Add(target.Name + "." + column.Name))
                    continue;
                result.Add(new UniqueColumnCandidate(
                    target.Name, column.Name, store.TableName, column.ColumnName,
                    UniqueConstraintCompiler.Violation(target.Name, column.Name)));
            }
        }
        Add(entity);
        foreach (var action in actions)
            foreach (var created in CreatedEntitiesOf(entity, action))
                if (FindEntity(created) is { } createdEntity)
                    Add(createdEntity);
        return result;
    }

    private static MethodDefinitionNode BuildSaveMethod(bool withUnique) {
        var entityVar = new Variable("entity");
        var keyVar = new Variable("key");
        var exVar = new Variable("ex");
        var failureVar = new Variable("failure");
        var concurrencyReturn = new Return(new Invoke(
            new Member(new NamedTypeReference("DomainFailure", "Poly.Runtime"), "Conflict"),
            new InterpolatedString(
                ["Concurrency conflict on '", "' '", "': the row changed after this request read it, so the request was not applied; retry it."],
                [entityVar, keyVar])));
        var catches = new List<CatchClause> {
            new(new NamedTypeReference("DbUpdateConcurrencyException"), null, new Block([concurrencyReturn])),
        };
        if (withUnique) {
            catches.Add(new CatchClause(
                new NamedTypeReference("DbUpdateException"),
                "ex",
                Stmts([
                    new Assignment(failureVar, new Invoke(
                        new Variable("UniqueFailure"), exVar)),
                    new IfStatement(
                        new NotEqual(failureVar, new Constant(null!)),
                        new Block([new Return(failureVar)])),
                    new ThrowStatement(new Constant(null!)) { IsRethrow = true },
                ])));
        }
        var bodyNodes = new List<Node> {
            new TryCatchFinally(
                new Block([
                    new Await(new Invoke(
                        new Member(new Invoke(DbMember("SaveChangesAsync"), new Variable("ct")), "ConfigureAwait"),
                        new Constant(false))),
                    new Return(new Constant(null!)),
                ]),
                CatchClauses: catches),
        };
        return new MethodDefinitionNode(
            "SaveAsync",
            new NamedTypeReference("Task", TypeArguments: [new OptionalTypeReference(new NamedTypeReference("DomainFailure", "Poly.Runtime"))]),
            [new Parameter("entity", TypeReference.To(typeof(string))),
             new Parameter("key", new OptionalTypeReference(TypeReference.To(typeof(object)))),
             new Parameter("ct", new NamedTypeReference("CancellationToken"))],
            new Block(bodyNodes),
            IsAsync: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
    }

    private static MethodDefinitionNode BuildUniqueFailureMethod(IReadOnlyList<UniqueColumnCandidate> columns) {
        var exVar = new Variable("ex");
        var innerVar = new Variable("inner");
        var messageVar = new Variable("message");
        var nodes = new List<Node> {
            new IfStatement(
                new Poly.AbstractSyntax.Nodes.Not(new Invoke(new Variable("IsUniqueViolation"), exVar)),
                new Block([new Return(new Constant(null!))])),
            new Assignment(innerVar, new Member(exVar, "InnerException")),
            new Assignment(messageVar, new Member(new NullForgiving(innerVar), "Message")),
        };
        Node Contains(string text) => new Invoke(
            new Member(messageVar, "Contains"),
            new Constant(text),
            new Member(new NamedTypeReference("StringComparison", "System"), "OrdinalIgnoreCase"));
        Node Pattern(string text) => Contains(text);
        foreach (var column in columns) {
            var tableColumn = $"{column.Table}.{column.DbColumn}";
            var indexName = $"IX_{column.Table}_{column.DbColumn}";
            var entityColumn = $"{column.Table}.{column.Column}";
            var condition = new Poly.AbstractSyntax.Nodes.Or(Pattern(tableColumn), new Poly.AbstractSyntax.Nodes.Or(Pattern(indexName), Pattern(entityColumn)));
            nodes.Add(new IfStatement(
                condition,
                new Block([new Return(new Invoke(
                    new Member(new NamedTypeReference("DomainFailure", "Poly.Runtime"), "Unique"),
                    new Constant(column.Violation),
                    new Constant($"{column.Entity}.{column.Column}"))) ])));
        }
        nodes.Add(new Return(new Constant(null!)));
        return new MethodDefinitionNode(
            "UniqueFailure",
            new OptionalTypeReference(new NamedTypeReference("DomainFailure", "Poly.Runtime")),
            [new Parameter("ex", new NamedTypeReference("DbUpdateException"))],
            Stmts(nodes),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
    }

    private static MethodDefinitionNode BuildIsUniqueViolationMethod() {
        var exVar = new Variable("ex");
        var innerVar = new Variable("inner");
        var typeVar = new Variable("type");
        var nameVar = new Variable("name");
        var propertyVar = new Variable("property");
        var codeVar = new Variable("code");
        var numberVar = new Variable("number");
        Node ConvertToInt32(Node value) => new Invoke(
            new Member(new NamedTypeReference("Convert", "System"), "ToInt32"), value);
        Node CodeCheck(Variable value, int first, int second) => new Poly.AbstractSyntax.Nodes.Or(
            new Equal(ConvertToInt32(value), new Constant(first)),
            new Equal(ConvertToInt32(value), new Constant(second)));
        Node Probe(string exceptionName, string propertyName, Variable value, int first, int second) =>
            new IfStatement(
                new Equal(nameVar, new Constant(exceptionName)),
                Stmts([
                    new Assignment(propertyVar, new Invoke(
                        new Member(typeVar, "GetProperty"), new Constant(propertyName))),
                    new IfStatement(
                        new NotEqual(propertyVar, new Constant(null!)),
                        Stmts([
                            new Assignment(value, new Invoke(new Member(propertyVar, "GetValue"), innerVar)),
                            new IfStatement(
                                new Poly.AbstractSyntax.Nodes.And(
                                    new NotEqual(value, new Constant(null!)),
                                    CodeCheck(value, first, second)),
                                new Block([new Return(new Constant(true))])),
                        ])),
                ]));
        var nodes = new List<Node> {
            new Assignment(innerVar, new Member(exVar, "InnerException")),
            new IfStatement(new Equal(innerVar, new Constant(null!)),
                new Block([new Return(new Constant(false))])),
            new Assignment(typeVar, new Invoke(new Member(innerVar, "GetType"))),
            new Assignment(nameVar, new Member(typeVar, "Name")),
            Probe("SqliteException", "SqliteExtendedErrorCode", codeVar, 2067, 1555),
            Probe("SqlException", "Number", numberVar, 2601, 2627),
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
