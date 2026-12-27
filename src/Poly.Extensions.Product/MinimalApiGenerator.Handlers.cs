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
    /// <summary>The single generated handler file for a persistent domain, or null when the
    /// domain exposes neither actions nor policies.</summary>
    internal CompilationUnitNode? GenerateHandlersCompilationUnit(string dbContextName) {
        var types = new List<TypeDefinitionNode>();
        foreach (var entity in _entities) {
            var actions = GetBehaviorActions(entity)
                .GroupBy(action => action.Name, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList();
            if (actions.Count > 0 && BuildActionsType(entity, actions, dbContextName) is { } actionsType)
                types.Add(actionsType);
            var policies = PolicyNamesOf(entity);
            if (policies.Count > 0)
                types.Add(BuildQueriesType(entity, policies, dbContextName));
        }
        if (types.Count == 0)
            return null;
        return new CompilationUnitNode(
            Usings: [
                "Microsoft.EntityFrameworkCore",
            ],
            Namespace: CSharpEmit.CSharpNamespace(_domain),
            Types: types,
            TopLevelStatements: null);
    }

    private static IReadOnlyList<string> PolicyNamesOf(Entity entity) =>
        [.. entity.Policies
            .Concat(entity.Stages.SelectMany(stage => stage.Policies))
            .Where(policy => !policy.IsInlineGuard)
            .Select(policy => policy.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)];

    private TypeDefinitionNode? BuildActionsType(Entity entity, IReadOnlyList<BehaviorAction> actions, string dbContextName) {
        var methods = new List<MethodDefinitionNode>();
        foreach (var action in actions) {
            if (BuildActionHandlerMethod(entity, action, dbContextName) is { } method)
                methods.Add(method);
        }
        return methods.Count == 0 ? null : HandlerType($"{entity.Name}Actions", dbContextName, methods);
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
        var dbField = new Member(new ThisReference(), "_db");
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
        };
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
        var ct = new Parameter("ct",
            new NamedTypeReference("CancellationToken", "System.Threading"), new Default());
        parameters.Add(ct);

        var returnType = action.IsVoid || action.ResultTypeName is null
            ? new NamedTypeReference("DomainResult", "Poly.Runtime")
            : new NamedTypeReference("DomainResult", "Poly.Runtime",
                TypeArguments: [HandlerParameterType(action.ResultTypeName)]);
        var taskType = new NamedTypeReference("Task", "System.Threading.Tasks",
            TypeArguments: [returnType]);

        var locals = new List<Node>();
        var nodes = new List<Node>();
        var entityVar = new Variable("entity");
        locals.Add(entityVar);

        var reads = ReadsOf(entity, action);
        var thisReads = reads.Roots.FirstOrDefault(root => root.Name == "this")?.Children ?? [];
        var query = BuildLoadedQuery(
            new Member(new Member(new ThisReference(), "_db"), Pluralizer.Pluralize(entity.Name)),
            thisReads);
        var keyParam = new Variable(keyParamName);
        var predicate = RouteKeyPredicate(entity, store, key, new Variable("x"), keyParam);
        var load = new Await(new Invoke(
            new Member(new Invoke(
                new Member(query, "SingleOrDefaultAsync"),
                new Lambda([new Parameter("x")], predicate),
                ct), "ConfigureAwait"),
            new Constant(false)));
        nodes.Add(new Assignment(entityVar, load));
        nodes.Add(new IfStatement(
            new Equal(entityVar, new Constant(null!)),
            new Block([FailureReturn(returnType, "MissingTarget",
                new Constant($"{entity.Name} not found."),
                new Constant($"{entity.Name}.{key.Name}"))])));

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
            nodes.Add(new Invoke(
                new Member(new Member(new ThisReference(), "_db"), "BumpVersions"),
                entityVar));
        }

        var saveCalls = new List<Node> {
            new Await(new Invoke(
                new Member(new Invoke(new Member(new Member(new ThisReference(), "_db"), "SaveChangesAsync"), ct), "ConfigureAwait"),
                new Constant(false))),
        };
        var conflictMessage = new InterpolatedString(
            [$"Concurrency conflict on '{entity.Name}' '", "': the row changed after this request read it, so the request was not applied; retry it."],
            [keyParam]);
        var conflictReturn = FailureReturn(returnType, "Conflict", conflictMessage);
        var concurrencyCatch = new CatchClause(
            new NamedTypeReference("DbUpdateConcurrencyException"),
            null,
            new Block([conflictReturn]));
        var uniqueCatch = new CatchClause(
            new NamedTypeReference("DbUpdateException"),
            null,
            BuildUniqueConflictCatch(entity, action, returnType, entityVar, resultVar, ct));
        nodes.Add(new TryCatchFinally(
            new Block(saveCalls),
            CatchClauses: [concurrencyCatch, uniqueCatch]));
        nodes.Add(new Return(resultVar));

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
            new("ct", new NamedTypeReference("CancellationToken", "System.Threading"), new Default()),
        };
        var ct = new Variable("ct");
        var entityVar = new Variable("entity");
        var reads = ReadsOfPolicy(entity, policyName);
        var thisReads = reads.Roots.FirstOrDefault(root => root.Name == "this")?.Children ?? [];
        var query = BuildLoadedQuery(
            new Member(new Member(new ThisReference(), "_db"), Pluralizer.Pluralize(entity.Name)),
            thisReads);
        var keyParam = new Variable(key.Name);
        var predicate = RouteKeyPredicate(entity, store, key, new Variable("x"), keyParam);
        var load = new Await(new Invoke(
            new Member(new Invoke(
                new Member(query, "SingleOrDefaultAsync"),
                new Lambda([new Parameter("x")], predicate),
                ct), "ConfigureAwait"),
            new Constant(false)));
        var nodes = new List<Node> {
            new Assignment(entityVar, load),
            new IfStatement(
                new Equal(entityVar, new Constant(null!)),
                new Block([new Return(new Constant(false))])),
            new Return(new Invoke(new Member(entityVar, policyName))),
        };
        return new MethodDefinitionNode(
            $"{DomainTypeMapping.ToPascalCase(policyName)}Async",
            new NamedTypeReference("Task", "System.Threading.Tasks",
                TypeArguments: [TypeReference.To(typeof(bool))]),
            parameters,
            new Block(nodes, [entityVar]),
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
                arguments.Add(new Member(new ThisReference(), "_db"));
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

    private static Node FailureReturn(Node returnType, string kind, Node message, Node? elementPath = null)
    {
        var failure = new Invoke(
            new Member(new NamedTypeReference("DomainFailure", "Poly.Runtime"), kind),
            elementPath is null ? [message] : [message, elementPath]);
        return new Return(new Invoke(new Member(returnType, "Failure"), failure));
    }

    private Node BuildUniqueConflictCatch(
        Entity entity, BehaviorAction action, Node returnType,
        Variable entityVar, Variable resultVar, Parameter ct) {
        var nodes = new List<Node>();
        var store = GetStorageEntity(entity);
        var checkedColumns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in store.Columns.Where(column => column.IsUnique)) {
            checkedColumns.Add(column.Name);
            var value = new Member(entityVar, column.Name);
            Node condition = new Await(new Invoke(
                new Member(new Invoke(
                    new Member(new Member(new Member(new ThisReference(), "_db"), Pluralizer.Pluralize(entity.Name)), "AnyAsync"),
                    new Lambda([new Parameter("row")], new Equal(new Member(new Variable("row"), column.Name), value)),
                    new Variable("ct")), "ConfigureAwait"),
                new Constant(false)));
            if (!column.IsRequired && column.ClrTypeName == "string")
                condition = new Poly.AbstractSyntax.Nodes.And(
                    new NotEqual(value, new Constant(null!)),
                    condition);
            nodes.Add(new IfStatement(
                condition,
                new Block([FailureReturn(returnType, "Unique",
                    new Constant(UniqueConstraintCompiler.Violation(entity.Name, column.Name)),
                    new Constant($"{entity.Name}.{column.Name}"))])));
        }
        foreach (var created in CreatedEntitiesOf(entity, action)) {
            if (!_storageLookup.TryGetValue(created, out var createdStore))
                continue;
            var resultValue = action.IsVoid || action.ResultTypeName != created
                ? null
                : (Node)new Member(resultVar, "Value");
            if (resultValue is null)
                continue;
            foreach (var column in createdStore.Columns.Where(column => column.IsUnique)) {
                if (!checkedColumns.Add(created + "." + column.Name))
                    continue;
                var value = new Member(resultValue, column.Name);
                Node condition = new Await(new Invoke(
                    new Member(new Invoke(
                        new Member(new Member(new Member(new ThisReference(), "_db"), Pluralizer.Pluralize(created)), "AnyAsync"),
                        new Lambda([new Parameter("row")], new Equal(new Member(new Variable("row"), column.Name), value)),
                        new Variable("ct")), "ConfigureAwait"),
                    new Constant(false)));
                if (!column.IsRequired && column.ClrTypeName == "string")
                    condition = new Poly.AbstractSyntax.Nodes.And(
                        new NotEqual(value, new Constant(null!)),
                        condition);
                nodes.Add(new IfStatement(
                    condition,
                    new Block([FailureReturn(returnType, "Unique",
                        new Constant(UniqueConstraintCompiler.Violation(created, column.Name)),
                        new Constant($"{created}.{column.Name}"))])));
            }
        }
        nodes.Add(new ThrowStatement(new Constant(null!)) { IsRethrow = true });
        return new Block(nodes);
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
