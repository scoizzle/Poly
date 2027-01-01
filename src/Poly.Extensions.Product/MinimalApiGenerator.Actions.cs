using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.Extensions.Storage;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (Actions) — action endpoints, contributed arguments, result switching.
public sealed partial class MinimalApiGenerator {
    /// <summary>Builds Syntax IR for action endpoints with try/catch, result switch, and entity-ref lookups.</summary>
    private void AppendActionEndpointStatements(List<Node> statements, Entity entity, string dbContextName) {
        // One route per action name. Stage copies share the entity method, which
        // already rejects the wrong stage; the representative carries the merged return shape.
        foreach (var ia in GetBehaviorActions(entity)
            .GroupBy(action => action.Name, StringComparer.Ordinal)
            .Select(RepresentativeAction)) {
            if (!ActionExposed(entity.Name, ia.Name))
                continue;
            var store = GetStorageEntity(entity);
            var key = RouteKeyFor(store);
            var keyName = key.Name;
            var keyType = key.ClrType;
            var pluralName = Pluralizer.Pluralize(entity.Name);
            var parentCtx = GetStorageEntity(entity).IsRoot ? null : GetAggregateParent(entity);
            // The structural navigation plan from StorageModel/AggregateModel: every reachable path, guarded
            // against cycles, is loaded before the action. Shape-only generation has no catalog metadata, so
            // only the one-hop floor below loads.
            var reads = _catalog is null ? null : ReadsOf(entity, ia);
            var needsPrincipal = ActionNeedsPrincipal(entity, ia.Name);

            var actionRoute = RouteFor(ApiRouteKind.Action, entity, ia.Name).Template;
            var useRouteHandler = parentCtx is null;
            string routeKeyName;
            Node? handlerKeyExpression = null;
            List<Parameter> actionParams = [];
            List<Node> preActionNodes = [];

            if (parentCtx is { } ctx) {
                var (pEntity, relNameRaw, _) = ctx;
                var pStore = GetStorageEntity(pEntity);
                var pKey = RouteKeyFor(pStore);
                var pKeyName = pKey.Name;
                var pKeyType = pKey.ClrType;
                var pascalRel = DomainTypeMapping.ToPascalCase(relNameRaw);
                var childKeyParam = DistinctChildKeyParam(pKeyName, keyName, entity.Name);
                var isCollection = IsCollectionNavigation(pStore, pascalRel);
                routeKeyName = isCollection ? childKeyParam : pKeyName;
                actionParams.Add(new Parameter(pKeyName, ClrTypeNode(pKeyType)));
                if (isCollection)
                    actionParams.Add(new Parameter(childKeyParam, ClrTypeNode(keyType)));
                if (ia.Parameters.Count > 0)
                    actionParams.Add(new Parameter("dto", new TypeReference(GetActionDtoName(entity, ia.Name))));
                actionParams.Add(new Parameter("db", new TypeReference(dbContextName)));

                // Parent + entity lookup + membership check
                preActionNodes.Add(Init("parentEntity",
                    LoadByRouteKey(Pluralizer.Pluralize(pEntity.Name), pStore, new Variable(pKeyName))));
                preActionNodes.Add(new IfStatement(new Equal(new Variable("parentEntity"), new Constant(null!)),
                    new Block(new Return(ProblemResponse(404, "Not Found", $"{pEntity.Name} not found", ApiRouteTable.NotFoundCode(_domainName, pEntity.Name))))));
                foreach (var nav in pStore.ReferenceNavigations.Where(n => n.PropertyName != pascalRel && n.IsEmitted && n.IsPublic))
                    preActionNodes.Add(LoadReference("parentEntity", nav.PropertyName));
                if (isCollection) {
                    preActionNodes.Add(Init("entity",
                        LoadByRouteKey(pluralName, store, new Variable(childKeyParam))));
                    preActionNodes.Add(new IfStatement(new Equal(new Variable("entity"), new Constant(null!)),
                        new Block(new Return(ProblemResponse(404, "Not Found", $"{entity.Name} not found", ApiRouteTable.NotFoundCode(_domainName, entity.Name))))));
                    var parentRelationship = FindRelationship(pEntity, relNameRaw)
                        ?? throw new InvalidOperationException(
                            $"Action endpoint for '{entity.Name}' could not find relationship '{relNameRaw}' on '{pEntity.Name}'.");
                    preActionNodes.Add(new IfStatement(
                        new Poly.AbstractSyntax.Nodes.Not(ChildMembershipExists(pEntity, entity,
                            parentRelationship, pKeyName, childKeyParam)),
                        new Block(new Return(ProblemResponse(404, "Not Found",
                            $"{entity.Name} not found for this {pEntity.Name}", ApiRouteTable.NotFoundCode(_domainName, entity.Name))))));
                }
                else {
                    var parentReferenceEmitted = pStore.ReferenceNavigations
                        .FirstOrDefault(nav => string.Equals(nav.PropertyName, pascalRel, StringComparison.Ordinal))
                        is { IsEmitted: true, IsPublic: true };
                    if (parentReferenceEmitted) {
                        var parEntry = new Invoke(new Member(new TypeReference("db"), "Entry"), new Variable("parentEntity"));
                        var parRef = new Invoke(new Member(parEntry, "Reference"), new Lambda([new Parameter("e")], new Member(new Variable("e"), pascalRel)));
                        preActionNodes.Add(new Await(new Invoke(new Member(parRef, "LoadAsync"))));
                        preActionNodes.Add(Init("entity", new Member(new Variable("parentEntity"), pascalRel)));
                    }
                    else {
                        var parentRelationship = FindRelationship(pEntity, relNameRaw)
                            ?? throw new InvalidOperationException(
                                $"Action endpoint for '{entity.Name}' could not find relationship '{relNameRaw}' on '{pEntity.Name}'.");
                        var parentRow = new Variable("__parentAction");
                        var parentPredicate = RouteKeyPredicate(pEntity, pStore, RouteKeyFor(pStore),
                            parentRow, new Variable(pKeyName));
                        var childQuery = new Invoke(
                            new Member(new Member(new Variable("db"), Pluralizer.Pluralize(pEntity.Name)), "Where"),
                            new Lambda([new Parameter(parentRow.Name)], parentPredicate));
                        var childSource = SingularChildQueryFromParent(pEntity, parentRelationship, entity,
                            parentRow, new Variable("db"),
                            ReadDtoRowName(pKeyName, childKeyParam, "dto", "db", parentRow.Name));
                        childQuery = new Invoke(
                            new Member(childQuery, "SelectMany"),
                            new Lambda([new Parameter(parentRow.Name)], childSource));
                        preActionNodes.Add(Init("entity",
                            ConfiguredAwait(new Invoke(new Member(childQuery, "FirstOrDefaultAsync")))));
                    }
                    preActionNodes.Add(new IfStatement(new Equal(new Variable("entity"), new Constant(null!)),
                        new Block(new Return(ProblemResponse(404, "Not Found", $"{entity.Name} not found", ApiRouteTable.NotFoundCode(_domainName, entity.Name))))));
                    handlerKeyExpression = key.Property is { } childKeyProperty
                        ? PropertyValueRead(childKeyProperty, new Variable("entity"))
                        : new Invoke(
                            new Member(new NamedTypeReference("Microsoft.EntityFrameworkCore.EF"), "Property"),
                            new Variable("entity"),
                            new Constant(DbContextGenerator.PrimaryKeyPropertyName(entity, store))) {
                            TypeArguments = [ClrTypeNode(key.ClrType)],
                        };
                }
            }
            else {
                routeKeyName = keyName;
                actionParams.Add(new Parameter(keyName, ClrTypeNode(keyType)));
                if (ia.Parameters.Count > 0)
                    actionParams.Add(new Parameter("dto", new TypeReference(GetActionDtoName(entity, ia.Name))));
                actionParams.Add(new Parameter("db", new TypeReference(dbContextName)));
            }

            if (needsPrincipal) {
                actionParams.Add(new Parameter("user", new NamedTypeReference("ClaimsPrincipal")));
                actionParams.Add(new Parameter("__principalMapper",
                    new NamedTypeReference("IPolyPrincipalMapper", Poly.Extensions.CSharp.CSharpEmit.CSharpNamespace(_domain))));
            }
            var handlerParamName = "actions";
            while (actionParams.Any(p => string.Equals(p.Name, handlerParamName, StringComparison.Ordinal)))
                handlerParamName += "2";
            actionParams.Add(new Parameter(handlerParamName, new TypeReference($"{entity.Name}Actions")));

            // Every local of the action body is drawn from this one set, so names are unique by construction: the route and body
            // parameters, the fixed locals, the loads' locals and the entity-parameter locals (a clash takes a numeric suffix).
            var locals = new HashSet<string>(["entity", "parentEntity", "dto", "db", "result", "ex", handlerParamName], StringComparer.Ordinal);
            foreach (var routeParameter in actionParams)
                locals.Add(routeParameter.Name);

            // ── Try body: handler invoke + result switch. The handler resolves entity-reference
            // parameters by their key in its own DbContext, so the endpoint passes the key once. ──
            var tryBody = new List<Node>();
            var invokeArgs = new List<Node>();
            foreach (var param in ia.Parameters) {
                if (param.IsEntityRef) {
                    Node given = new Member(new Variable("dto"), ActionDtoPropertyName(param));
                    // An absent key for a required reference is no target: 404 before the handler, whose
                    // own null-key answer is the action's typed Required failure.
                    if (param.IsRequired && !useRouteHandler) {
                        tryBody.Add(new IfStatement(new Equal(given, new Constant(null!)),
                            new Block(new Return(ProblemResponse(404, "Not Found", $"{param.DomainType} not found", ApiRouteTable.NotFoundCode(_domainName, param.DomainType))))));
                    }
                    invokeArgs.Add(given);
                }
                else invokeArgs.Add(new Member(new Variable("dto"), ActionDtoPropertyName(param)));
            }
            if (reads is not null) {
                // The handler loads "this" and every entity-reference parameter's reads.
                var handlerRoots = new HashSet<string>(StringComparer.Ordinal) { "this" };
                foreach (var param in ia.Parameters)
                    if (param.IsEntityRef)
                        handlerRoots.Add(param.Name);
                RequireEveryRootLoaded(reads, handlerRoots);
            }
            List<Node> handlerArgs = [handlerKeyExpression ?? new Variable(routeKeyName), .. invokeArgs];
            if (needsPrincipal)
                handlerArgs.Add(new Variable("__principal"));
            var handlerCall = new Invoke(
                new Member(new Variable(handlerParamName), useRouteHandler
                    ? ActionRouteMethodName(entity, ia.Name)
                    : $"{DomainTypeMapping.ToPascalCase(ia.Name)}Async"),
                [.. handlerArgs]);
            tryBody.Add(Init("result", ConfiguredAwait(handlerCall)));

            var failureNodes = new List<Node>();
            var hasEntityRef = ia.Parameters.Any(param => param.IsEntityRef);
            if (hasEntityRef || useRouteHandler) {
                // A key that names no row is the host's 404, not the generic 500 for MissingTarget.
                var resultError = new NullForgiving(new Member(new Variable("result"), "Error"));
                Node missing = new Equal(
                    new Member(resultError, "Kind"),
                    new Member(new NamedTypeReference("DomainFailureKind", "Poly.Runtime"), "MissingTarget"));
                if (!hasEntityRef) {
                    // A body/action MissingTarget still follows the domain status table; only the route's own
                    // missing-record 404 code is remapped here.
                    missing = new Poly.AbstractSyntax.Nodes.And(missing,
                        new Equal(new Member(resultError, "Code"), new Constant(ApiRouteTable.NotFoundCode(_domainName, entity.Name))));
                }
                failureNodes.Add(new IfStatement(
                    missing,
                    new Block([new Return(new Invoke(
                        new Variable("StatusProblem"),
                        new Constant(404),
                        new Constant("Not Found"),
                        new Member(new NullForgiving(new Member(new Variable("result"), "Error")), "Message"),
                        new Member(new NullForgiving(new Member(new Variable("result"), "Error")), "Code")))])));
            }
            failureNodes.Add(DomainFailureReturn(new Variable("result")));
            var failure = new Block(failureNodes);
            if (ia.IsVoid) {
                tryBody.Add(new IfStatement(
                    new Member(new Variable("result"), "IsSuccess"),
                    new Block(new Return(new Invoke(new Member(new TypeReference("Results"), "NoContent")))),
                    failure));
            }
            else {
                tryBody.Add(new IfStatement(
                    new Member(new Variable("result"), "IsSuccess"),
                    new Block(new Return(new Invoke(new Member(new TypeReference("Results"), "Ok"), new Member(new Variable("result"), "Value")))),
                    failure));
            }

            // Catch: logs the exception, then a ProblemDetails 500 with no exception text.
            var catchBody = new Block(
                new Invoke(new Member(new Member(new TypeReference(AppVar), "Logger"), "LogError"),
                    new Variable("ex"), new Constant("Action {Action} failed"), new Constant($"{entity.Name}.{ia.Name}")),
                new Return(ProblemResponse(500, "Internal Server Error")));

            var bodyNodes = new List<Node>(preActionNodes);
            if (needsPrincipal) {
                bodyNodes.Add(Init("__principal", new Invoke(
                    new Member(new Variable("__principalMapper"), "Map"),
                    new Variable("user"))));
            }
            bodyNodes.Add(new TryCatchFinally(
                Stmts(tryBody),
                CatchClauses: [new CatchClause(new NamedTypeReference("Exception"), "ex", catchBody)]));

            Node mapCall = new Invoke(
                new Member(new TypeReference(AppVar), "MapPost"),
                new Constant(actionRoute),
                new Lambda([.. actionParams],
                    Stmts(bodyNodes)));
            if (needsPrincipal)
                mapCall = RequireActorAuthorization(mapCall, entity, ia.Name);
            statements.Add(mapCall);
        }
    }

    /// <summary>
    /// Loads what the action reads below <paramref name="variable"/>: for each node its navigation (unless
    /// <paramref name="loaded"/> already has it), then, for what is read through it, the same for the loaded target. A single
    /// link is read into a local and skipped when empty; a collection is walked item by item over a snapshot (the loads fill
    /// other collections by fixup, never this one). Every statement is explicit: no reflection and no string path.
    /// </summary>
    private static void AppendReadLoads(
        List<Node> sink, string variable, IReadOnlyList<ReadNode> children, IReadOnlySet<string> loaded, ISet<string> locals,
        bool configureAwait = false) {
        foreach (var child in children) {
            if (!loaded.Contains(child.Navigation))
                sink.Add(child.IsCollection
                    ? LoadCollection(variable, child.Navigation, configureAwait)
                    : LoadReference(variable, child.Navigation, configureAwait));
            if (child.Children.Count == 0)
                continue;
            var target = FreshLocal(locals, variable + child.Navigation);
            var below = new List<Node>();
            if (child.IsCollection) {
                var item = FreshLocal(locals, target + "Item");
                AppendReadLoads(below, item, child.Children, new HashSet<string>(), locals, configureAwait);
                sink.Add(new ForEachLoop(new Variable(item),
                    new Invoke(new Member(new Member(new Variable(variable), child.Navigation), "ToList")), Stmts(below)));
            }
            else {
                AppendReadLoads(below, target, child.Children, new HashSet<string>(), locals, configureAwait);
                sink.Add(Init(target, new Member(new Variable(variable), child.Navigation)));
                sink.Add(new IfStatement(new NotEqual(new Variable(target), new Constant(null!)), Stmts(below)));
            }
        }
    }

    /// <summary><paramref name="name"/>, or the first <c>name2</c>, <c>name3</c>, … not yet drawn from <paramref name="locals"/>.</summary>
    private static string FreshLocal(ISet<string> locals, string name) {
        var local = name;
        for (var n = 2; !locals.Add(local); n++)
            local = name + n;
        return local;
    }

    /// <summary>
    /// A tree root with reads that no host parameter consumed (a renamed parameter, a mapping bug) would load nothing and the
    /// action would answer from less than it reads. That is a generation error, never a quieter host.
    /// </summary>
    internal static void RequireEveryRootLoaded(ActionReads reads, IReadOnlySet<string> loadedRoots) {
        foreach (var root in reads.Roots) {
            if (root.Children.Count > 0 && !loadedRoots.Contains(root.Name))
                throw new ActionReadsRefusedException(
                    $"Action '{reads.Entity}.{reads.Action}' cannot be served over HTTP: it reads '{root.Render()}' through "
                    + $"'{root.Name}', which matches no parameter of the route.");
        }
    }

    /// <summary><c>db.BumpVersions(entity);</c>: the optimistic-concurrency step before an action's save (#626, #653).</summary>
    private static Node BumpVersionsCall() =>
        new Invoke(new Member(new TypeReference("db"), "BumpVersions"), new Variable("entity"));

    /// <summary><c>await db.Entry(x).Collection(e =&gt; e.Nav).LoadAsync();</c></summary>
    private static Node LoadCollection(string entityVariable, string navigation, bool configureAwait = false) {
        var entry = new Invoke(new Member(new TypeReference("db"), "Entry"), new Variable(entityVariable));
        var collection = new Invoke(new Member(entry, "Collection"), new Lambda([new Parameter("e")], new Member(new Variable("e"), navigation)));
        var load = new Invoke(new Member(collection, "LoadAsync"));
        return configureAwait ? ConfiguredAwait(load) : new Await(load);
    }

    /// <summary><c>await db.Entry(x).Reference(e =&gt; e.Nav).LoadAsync();</c></summary>
    private static Node LoadReference(string entityVariable, string navigation, bool configureAwait = false) {
        var entry = new Invoke(new Member(new TypeReference("db"), "Entry"), new Variable(entityVariable));
        var reference = new Invoke(new Member(entry, "Reference"), new Lambda([new Parameter("e")], new Member(new Variable("e"), navigation)));
        var load = new Invoke(new Member(reference, "LoadAsync"));
        return configureAwait ? ConfiguredAwait(load) : new Await(load);
    }

    /// <summary>
    /// When a compiled constraint injected parameters, the lowered action lists
    /// them after the DSL parameters. The lambda already has a matching name
    /// (the host's <c>db</c>) or gains one. The entity call passes the same
    /// suffix. The lowered catalog is the bind surface; the generator never
    /// asks the runtime cache to lower again.
    /// </summary>
    private void AppendContributedArguments(
        Entity entity,
        BehaviorAction ia,
        List<Parameter> actionParams,
        List<Node> invokeArgs) {
        if (RuntimeAnalysisCache.Session(_domain).ConstraintCompilers.Count == 0)
            return;
        var method = ModuleMethod(entity, ia.Name);
        if (method?.Parameters is not { Count: > 0 } parameters)
            return;
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var param in ia.Parameters)
            declared.Add(param.Name);
        var arguments = new Dictionary<string, Node>(StringComparer.Ordinal);
        for (var i = 0; i < ia.Parameters.Count && i < invokeArgs.Count; i++)
            arguments[ia.Parameters[i].Name] = invokeArgs[i];
        invokeArgs.Clear();
        foreach (var parameter in parameters) {
            if (declared.Contains(parameter.Name)) {
                if (!arguments.TryGetValue(parameter.Name, out var argument))
                    throw new InvalidOperationException(
                        $"Action '{entity.Name}.{ia.Name}' carries module parameter '{parameter.Name}' "
                        + "without a route argument.");
                invokeArgs.Add(argument);
                continue;
            }
            if (!actionParams.Exists(p => string.Equals(p.Name, parameter.Name, StringComparison.Ordinal)))
                actionParams.Add(new Parameter(parameter.Name, parameter.TypeReference));
            invokeArgs.Add(new Variable(parameter.Name));
        }
    }
}