using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Extensions.Storage;
using Poly.Interpretation;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (Subscribers) — #560: a `when` subscription is a function of persisted state, so a route that can
// transition a watched entity loads the stored watchers and registers them before the module runs. The host decides only
// what to load; registration (InitializeSubscriptions) and the handlers are the module's.
public sealed partial class MinimalApiGenerator {
    private const string SubscriberLoaderMethod = "LoadAsync";

    private bool _restoresSubscribers;

    /// <summary>One watched navigation: every <c>when</c> its entity declares on it, at entity level or in a stage.</summary>
    private sealed record WatchedNavigation(Entity Watcher, StorageNavigation Navigation, IReadOnlyList<StageSubscription> Subscriptions) {
        public string Token => $"{Watcher.Name}.{Navigation.PropertyName}";
        /// <summary>A relationship with a resolved inverse navigation notifies through that inverse at notify time;
        /// only a one-way navigation needs its watcher rows restored by the host.</summary>
        public bool RequiresRestore => Navigation.InversePropertyName is null;
    }

    /// <summary>The stages a route's effects can move an entity into, and the entities they create. Types and stages, never
    /// instances: conditions are ignored, so it is a superset of what one request does.</summary>
    private sealed class StageMoves {
        public HashSet<(string Entity, string Stage)> Stages { get; } = [];
        public HashSet<string> Created { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Visited { get; } = new(StringComparer.Ordinal);
        public List<(string Entity, string Relationship)> CreateIns { get; } = [];
    }

    private IReadOnlyList<WatchedNavigation>? _watchedNavigations;

    private IReadOnlyList<WatchedNavigation> WatchedNavigations => _watchedNavigations ??= [..
        from entity in _entities
        let store = GetStorageEntity(entity)
        from navigation in store.CollectionNavigations.Concat(store.ReferenceNavigations)
        let subscriptions = entity.Subscriptions.Concat(entity.Stages.SelectMany(s => s.Subscriptions))
            .Where(s => string.Equals(s.RelationshipName, navigation.Source.Name, StringComparison.Ordinal)).ToList()
        where subscriptions.Count > 0
        select new WatchedNavigation(entity, navigation, subscriptions)];

    /// <summary>
    /// The call that restores the stored watchers of everything <paramref name="moves"/> can transition, or nothing when it
    /// transitions nothing whose handler needs state loaded. Inverse-resolved subscriptions need no restoration when their
    /// effects read no navigations, but still need the loader when a handler reads through the watcher. Cascades still
    /// propagate through every fired subscription so a route that only triggers an inverse watcher can still reach a
    /// one-way watcher whose handler runs in the cascade.
    /// </summary>
    private bool NeedsSubscriberLoad(WatchedNavigation watched) =>
        watched.RequiresRestore
        || ReadsOfSubscriptions(watched.Watcher, watched.Subscriptions, includeRelationship: false)
            .Roots.Any(root => root.Children.Count > 0);

    private IEnumerable<Node> RestoreSubscribersCall(StageMoves moves, Node cancellationToken) {
        if (_catalog is null)
            return [];
        var fired = FiredBy(moves);
        if (fired.Count == 0)
            return [];
        var cascade = new StageMoves();
        var handled = new HashSet<StageSubscription>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        for (var pending = fired; pending.Count > 0; pending = FiredBy(cascade).Where(f => !handled.Contains(f.Subscription)).ToList()) {
            foreach (var (watched, subscription) in pending) {
                if (!handled.Add(subscription))
                    continue;
                CollectMoves(watched.Watcher, subscription.Effects, cascade);
            }
        }
        var created = moves.Created.Concat(cascade.Created).ToHashSet(StringComparer.Ordinal);
        var cascaded = FiredBy(cascade);
        // A handler that creates can hand the action a row only the handler reached, so the action's own moves stay in play.
        if (cascade.Created.Count > 0)
            cascaded.AddRange(fired);
        var restoreFired = fired.Where(f => NeedsSubscriberLoad(f.Watched)).ToList();
        var restoreCascaded = cascaded.Where(f => NeedsSubscriberLoad(f.Watched)).ToList();
        if (restoreFired.Count == 0 && restoreCascaded.Count == 0)
            return [];
        _restoresSubscribers = true;
        return [ConfiguredAwait(new Invoke(
            new Member(new NamedTypeReference($"{_domain.Name}SubscriberLoader"), SubscriberLoaderMethod),
            Db, new Constant(Tokens(restoreFired, created)), new Constant(Tokens(restoreCascaded, created)), cancellationToken))];
    }

    /// <summary>
    /// <c>Watcher.Nav</c> asks for the stored watchers of the loaded targets. A created target's watchers are instances the
    /// route already loaded, so <c>Watcher</c> alone asks for what those read.
    /// </summary>
    private static string Tokens(IEnumerable<(WatchedNavigation Watched, StageSubscription Subscription)> fired, IReadOnlySet<string> created) =>
        string.Join(',', fired.SelectMany(f => created.Contains(f.Watched.Navigation.TargetEntityName)
            ? new[] { f.Watched.Token, f.Watched.Watcher.Name }
            : [f.Watched.Token]).Distinct(StringComparer.Ordinal));

    private List<(WatchedNavigation Watched, StageSubscription Subscription)> FiredBy(StageMoves moves) => [..
        from watched in WatchedNavigations
        from subscription in watched.Subscriptions
        where subscription.StageNames.Any(stage => moves.Stages.Contains((watched.Navigation.TargetEntityName, stage)))
        select (watched, subscription)];

    private StageMoves MovesOfAction(Entity entity, string actionName) {
        var moves = new StageMoves();
        CollectActionMoves(entity.Name, actionName, moves);
        return moves;
    }

    private StageMoves MovesOfCreate(Entity entity) {
        var moves = new StageMoves();
        CollectCreateMoves(entity.Name, moves);
        return moves;
    }

    private void CollectActionMoves(string entityName, string actionName, StageMoves moves) {
        if (!moves.Visited.Add($"action:{entityName}:{actionName}") || FindEntity(entityName) is not { } entity)
            return;
        foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(s => s.Actions))
            .Where(a => string.Equals(a.Name, actionName, StringComparison.Ordinal)))
            CollectMoves(entity, action.Effects, moves);
    }

    private void CollectCreateMoves(string entityName, StageMoves moves) {
        moves.Created.Add(entityName);
        if (FindEntity(entityName) is { InitialStage: { } initial } entity)
            CollectEntryMoves(entity, initial.Name, moves);
    }

    private void CollectEntryMoves(Entity entity, string stageName, StageMoves moves) {
        if (!moves.Stages.Add((entity.Name, stageName)))
            return;
        foreach (var stage in entity.Stages.Where(s => string.Equals(s.Name, stageName, StringComparison.Ordinal)))
            CollectMoves(entity, stage.OnEntryEffects, moves);
    }

    /// <summary>Adds what <paramref name="effects"/>, run on <paramref name="entity"/>, can move and create, through every action
    /// they invoke and every entry and exit they run. <paramref name="binders"/> types the enclosing <c>for</c> binders.</summary>
    private void CollectMoves(Entity entity, IEnumerable<Effect> effects, StageMoves moves, IReadOnlyDictionary<string, string>? binders = null) {
        foreach (var effect in effects) {
            switch (effect) {
                case CompositeEffect composite:
                    CollectMoves(entity, composite.Effects, moves, binders);
                    break;
                case ConditionalEffect conditional:
                    CollectMoves(entity, conditional.ThenEffects.Concat(conditional.ElseEffects ?? []), moves, binders);
                    break;
                case StageTransitionEffect transition:
                    CollectEntryMoves(entity, transition.TargetStage.StageName, moves);
                    // The stage it leaves is known only at run time.
                    if (moves.Visited.Add($"exit:{entity.Name}"))
                        CollectMoves(entity, entity.Stages.SelectMany(s => s.OnExitEffects), moves);
                    break;
                case InvokeActionEffect { TargetRelationship: null } self:
                    CollectActionMoves(entity.Name, self.ActionName, moves);
                    break;
                case InvokeActionEffect invoke when _analysis.GetMetadata<CrossDomainInvokeMetadata>(invoke) is not null:
                    break;
                case InvokeActionEffect invoke:
                    CollectActionMoves(
                        binders?.GetValueOrDefault(invoke.TargetRelationship!) ?? RequireTarget(entity, invoke.TargetRelationship!),
                        invoke.ActionName, moves);
                    break;
                case ForEachInvokeEffect fanOut:
                    CollectActionMoves(RequireTarget(entity, fanOut.RelationshipName), fanOut.ActionName, moves);
                    break;
                case ForEachEffect forEach:
                    CollectMoves(entity, forEach.Body, moves, new Dictionary<string, string>(
                        binders ?? new Dictionary<string, string>(), StringComparer.Ordinal) {
                        [forEach.BinderName] = RequireTarget(entity, forEach.RelationshipName),
                    });
                    break;
                case CreateEntityInstance create:
                    CollectCreateMoves(create.Type.TypeName, moves);
                    break;
                case CreateEntityInRelationshipEffect createIn:
                    moves.CreateIns.Add((entity.Name, createIn.RelationshipName));
                    CollectCreateMoves(RequireTarget(entity, createIn.RelationshipName), moves);
                    break;
                case AssignEffect or LinkEffect or UnlinkEffect:
                    break;
            }
        }
    }

    private string RequireTarget(Entity entity, string relationshipName) =>
        RelationshipTarget(entity.Name, relationshipName)
        ?? throw new ActionReadsRefusedException(
            $"'{entity.Name}.{relationshipName}' cannot be served over HTTP: no relationship has that name, so what it transitions is unknown.");

    /// <summary>
    /// The local function every such route calls. It walks the comma-delimited tokens one at a time, restoring only the
    /// one-way watchers each token names. Tracked watcher rows are restored from the change tracker directly (loading
    /// only their own subscription reads); untracked matching watchers are queried with those same bounded reads. The
    /// first round is the route's own; cascaded tokens are re-queued only when a round made progress, and each token
    /// and target key is processed once.
    /// </summary>
    private TypeDefinitionNode? BuildSubscriberLoaderType(string dbContextName) {
        if (!_restoresSubscribers)
            return null;
        var restoreWatchers = WatchedNavigations.Where(NeedsSubscriberLoad).ToList();
        if (restoreWatchers.Count == 0)
            return null;
        var loaderTypeName = $"{_domain.Name}SubscriberLoader";
        var locals = new HashSet<string>([
            "db", "moved", "cascaded", "ct", "entry", "e", "t",
        ], StringComparer.Ordinal);
        NamedTypeReference CollectionType(string name) => new("System.Collections.Generic." + name, TypeArguments: [TypeReference.To(typeof(string))]);
        var intList = new NamedTypeReference("List", TypeArguments: [TypeReference.To(typeof(int))]);
        var intCollectionType = CollectionType("HashSet");
        var queueType = CollectionType("Queue");

        Node EntryOf(Node variable) => new Invoke(new Member(new Variable("db"), "Entry"), variable);
        Node Tracked(Entity entity) => new Invoke(new Member(new Member(new Variable("db"), "ChangeTracker"), "Entries")) {
            TypeArguments = [new TypeReference(VisibleType(entity.Name))],
        };
        Expression KeyOfEntry(Node entry, Entity entity) => new Member(
            new Invoke(new Member(entry, "Property"), new Constant(ShadowKeyOf(entity))) {
                TypeArguments = [ClrTypeNode(PrimaryKeyClrTypeOf(entity))]
            },
            "CurrentValue");
        Node StoredKey(Node row, Entity entity) =>
            new Invoke(new Member(new TypeReference("Microsoft.EntityFrameworkCore.EF"), "Property"), row, new Constant(ShadowKeyOf(entity))) {
                TypeArguments = [ClrTypeNode(PrimaryKeyClrTypeOf(entity))]
            };
        Lambda On(string parameter, Func<Variable, Node> body) => new([new Parameter(parameter)], body(new Variable(parameter)));

        var seenName = FreshLocal(locals, "seen");
        var queuedName = FreshLocal(locals, "queued");
        var roundsName = FreshLocal(locals, "rounds");
        var tokenName = FreshLocal(locals, "token");
        var progressBeforeName = FreshLocal(locals, "progressBefore");
        var nextPartsName = FreshLocal(locals, "nextTokens");
        var nextTokenName = FreshLocal(locals, "nextToken");

        var nodes = new List<Node> {
            Init(seenName, new New(intCollectionType)),
            Init(queuedName, new New(intCollectionType)),
            Init(roundsName, new New(queueType)),
        };
        var helperMethods = new List<MethodDefinitionNode>();
        var whileBody = new List<Node> {
            Init(tokenName, new Invoke(new Member(new Variable(roundsName), "Dequeue"))),
            new Invoke(new Member(new Variable(queuedName), "Remove"), new Variable(tokenName)),
        };
        var restoredKeysLocals = new List<string>();

        foreach (var group in restoreWatchers.GroupBy(w => w.Watcher)) {
            var watcher = group.Key;
            var restoredKeysName = FreshLocal(locals, DomainTypeMapping.ToCamelCase(watcher.Name) + "RestoredKeys");
            nodes.Add(Init(restoredKeysName, new New(intList)));
            restoredKeysLocals.Add(restoredKeysName);
            var needsRestore = group.Any(w => w.RequiresRestore);
            var subscriptionLoadPlan = QueryLoadPlans.FindSubscriptionPlan(watcher.Name, "*", needsRestore)
                ?? throw new InvalidOperationException(
                    $"QueryLoadPlanMetadata has no subscription load plan for '{watcher.Name}'.");
            var readChildren = subscriptionLoadPlan.Reads.Roots
                .FirstOrDefault(root => string.Equals(root.Name, "this", StringComparison.Ordinal))?.Children ?? [];
            var subscriptionRootPlan = subscriptionLoadPlan.RootPlans
                .FirstOrDefault(root => string.Equals(root.Name, "this", StringComparison.Ordinal))
                ?? new QueryLoadRootPlan("this", watcher.Name, [], subscriptionLoadPlan.Estimates, QueryLoadShape.Single,
                    QueryLoadSplitReason.None, null, false);
            string? readHelperName = null;
            if (readChildren.Count > 0) {
                readHelperName = $"Load{DomainTypeMapping.ToPascalCase(watcher.Name)}ReadsAsync";
                helperMethods.Add(BuildWatcherReadsMethod(readHelperName, dbContextName, watcher, readChildren));
            }
            var restoredKeys = new Variable(restoredKeysName);

            foreach (var watched in group) {
                var target = FindEntity(watched.Navigation.TargetEntityName)!;
                var targetKeysName = FreshLocal(locals,
                    DomainTypeMapping.ToCamelCase(watcher.Name) + DomainTypeMapping.ToPascalCase(watched.Navigation.PropertyName) + "Keys");
                var entry = new Variable("entry");
                var keyName = FreshLocal(locals, DomainTypeMapping.ToCamelCase(watcher.Name) + "Key");
                var key = new Variable(keyName);
                var branch = new List<Node> {
                    Init(targetKeysName, new New(intList)),
                    new ForEachLoop(entry, Tracked(target), Stmts([
                        Init(keyName, KeyOfEntry(entry, target)),
                        new IfStatement(
                            new Poly.AbstractSyntax.Nodes.Not(new Invoke(
                                new Member(new Variable(seenName), "Add"),
                                new InterpolatedString([watched.Token + " ", ""], [key]))),
                            new Block([new ContinueStatement()])),
                        new Invoke(new Member(new Variable(targetKeysName), "Add"), key),
                    ])),
                };

                var row = new Variable("e");
                Node targetMatch = watched.Navigation.IsCollection
                    ? new Invoke(new Member(new Member(row, watched.Navigation.PropertyName), "Any"),
                        On("t", t => new Invoke(new Member(new Variable(targetKeysName), "Contains"), StoredKey(t, target))))
                    : new Invoke(new Member(new Variable(targetKeysName), "Contains"),
                        StoredKey(new NullForgiving(new Member(row, watched.Navigation.PropertyName)), target));
                Node predicate = new Poly.AbstractSyntax.Nodes.And(
                    new Poly.AbstractSyntax.Nodes.Not(new Invoke(
                        new Member(restoredKeys, "Contains"), StoredKey(row, watcher))),
                    targetMatch);
                Node query = new Invoke(
                    new Member(new Member(new Variable("db"), Pluralizer.Pluralize(watcher.Name)), "Where"),
                    new Lambda([new Parameter("e")], predicate));
                query = BuildLoadedQuery(query, subscriptionRootPlan);
                var rowsName = FreshLocal(locals, DomainTypeMapping.ToCamelCase(watcher.Name) + "Rows");
                var rowName = FreshLocal(locals, DomainTypeMapping.ToCamelCase(watcher.Name) + "Row");
                var rowVariable = new Variable(rowName);
                var rowKeyName = FreshLocal(locals, rowName + "Key");
                var rowKey = new Variable(rowKeyName);
                branch.Add(new IfStatement(
                    new GreaterThan(new Member(new Variable(targetKeysName), "Count"), new Constant(0)),
                    Stmts([
                        Init(rowsName, ConfiguredAwait(new Invoke(
                            new Member(query, "ToListAsync"), new Variable("ct")))),
                        new ForEachLoop(rowVariable, new Variable(rowsName), Stmts([
                            Init(rowKeyName, KeyOfEntry(EntryOf(rowVariable), watcher)),
                            new IfStatement(
                                new Invoke(new Member(restoredKeys, "Contains"), rowKey),
                                new Block([new ContinueStatement()])),
                            new Invoke(new Member(restoredKeys, "Add"), rowKey),
                            .. (needsRestore ? [new Invoke(new Member(rowVariable, "InitializeSubscriptions"))] : Array.Empty<Node>()),
                        ])),
                    ])));
                whileBody.Add(new IfStatement(
                    new Equal(new Variable(tokenName), new Constant(watched.Token)),
                    Stmts(branch)));
            }

            var trackedEntry = new Variable("entry");
            var trackedEntryListName = FreshLocal(locals, DomainTypeMapping.ToCamelCase(watcher.Name) + "TrackedEntries");
            var trackedRowName = FreshLocal(locals, DomainTypeMapping.ToCamelCase(watcher.Name) + "TrackedRow");
            var trackedRow = new Variable(trackedRowName);
            var trackedKeyName = FreshLocal(locals, trackedRowName + "Key");
            var trackedKey = new Variable(trackedKeyName);
            var trackedBranch = new List<Node> {
                Init(trackedEntryListName, new Invoke(new Member(Tracked(watcher), "ToList"))),
                new ForEachLoop(trackedEntry, new Variable(trackedEntryListName), Stmts([
                    Init(trackedRowName, new Member(trackedEntry, "Entity")),
                    Init(trackedKeyName, KeyOfEntry(trackedEntry, watcher)),
                    new IfStatement(
                        new Invoke(new Member(restoredKeys, "Contains"), trackedKey),
                        new Block([new ContinueStatement()])),
                    .. (readHelperName is null ? Array.Empty<Node>() : [ConfiguredAwait(new Invoke(
                        new Member(new NamedTypeReference(loaderTypeName), readHelperName),
                        new Variable("db"), trackedRow, new Variable("ct")))]),
                    new Invoke(new Member(restoredKeys, "Add"), trackedKey),
                    .. (needsRestore ? [new Invoke(new Member(trackedRow, "InitializeSubscriptions"))] : Array.Empty<Node>()),
                ])),
            };
            whileBody.Add(new IfStatement(
                new Equal(new Variable(tokenName), new Constant(watcher.Name)),
                Stmts(trackedBranch)));
        }

        Node Progress() {
            Node total = new Member(new Variable(seenName), "Count");
            foreach (var keys in restoredKeysLocals)
                total = new Poly.AbstractSyntax.Nodes.Add(total, new Member(new Variable(keys), "Count"));
            return total;
        }
        whileBody.Insert(2, Init(progressBeforeName, Progress()));
        whileBody.Add(new IfStatement(
            new GreaterThan(Progress(), new Variable(progressBeforeName)),
            Stmts([
                Init(nextPartsName, new Invoke(new Member(new Variable("cascaded"), "Split"), new Constant(','))),
                new ForEachLoop(new Variable(nextTokenName), new Variable(nextPartsName), Stmts([
                    new IfStatement(
                        new Poly.AbstractSyntax.Nodes.And(
                            new GreaterThan(new Member(new Variable(nextTokenName), "Length"), new Constant(0)),
                            new Invoke(new Member(new Variable(queuedName), "Add"), new Variable(nextTokenName))),
                        new Block([new Invoke(new Member(new Variable(roundsName), "Enqueue"), new Variable(nextTokenName))])),
                ])),
            ])));
        nodes.Add(new Invoke(new Member(new NamedTypeReference(loaderTypeName), "Enqueue"),
            new Variable(roundsName), new Variable(queuedName), new Variable("moved")));
        nodes.Add(new Invoke(new Member(new NamedTypeReference(loaderTypeName), "Enqueue"),
            new Variable(roundsName), new Variable(queuedName), new Variable("cascaded")));
        nodes.Add(new WhileLoop(
            new GreaterThan(new Member(new Variable(roundsName), "Count"), new Constant(0)),
            Stmts(whileBody)));
        helperMethods.Add(BuildEnqueueMethod(queueType, intCollectionType));
        var method = new MethodDefinitionNode(
            SubscriberLoaderMethod,
            new NamedTypeReference("Task"),
            Parameters: [
                new Parameter("db", new TypeReference(dbContextName)),
                new Parameter("moved", TypeReference.To(typeof(string))),
                new Parameter("cascaded", TypeReference.To(typeof(string))),
                new Parameter("ct", new NamedTypeReference("CancellationToken")),
            ],
            Body: Stmts(nodes),
            IsStatic: true,
            IsAsync: true,
            AccessModifier: Poly.Introspection.AccessModifier.Internal);
        return new TypeDefinitionNode(
            loaderTypeName,
            Methods: [method, .. helperMethods],
            AccessModifier: Poly.Introspection.AccessModifier.Internal) {
            IsStatic = true,
            BlankLineBetweenMembers = true,
        };
    }

    private static MethodDefinitionNode BuildEnqueueMethod(Node queueType, Node setType) {
        var rounds = new Parameter("rounds", queueType);
        var queued = new Parameter("queued", setType);
        var tokens = new Parameter("tokens", TypeReference.To(typeof(string)));
        var parts = new Variable("parts");
        var token = new Variable("token");
        return new MethodDefinitionNode(
            "Enqueue",
            new TypeReference("void"),
            Parameters: [rounds, queued, tokens],
            Body: Stmts([
                Init(parts.Name, new Invoke(new Member(tokens, "Split"), new Constant(','))),
                new ForEachLoop(token, parts, Stmts([
                    new IfStatement(
                        new Poly.AbstractSyntax.Nodes.And(
                            new GreaterThan(new Member(token, "Length"), new Constant(0)),
                            new Invoke(new Member(queued, "Add"), token)),
                        new Block([new Invoke(new Member(rounds, "Enqueue"), token)])),
                ])),
            ]),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
    }

    private MethodDefinitionNode BuildWatcherReadsMethod(
        string helperName, string dbContextName, Entity watcher, IReadOnlyList<ActionReadNode> reads) {
        var locals = new HashSet<string>(["db", "row", "ct"], StringComparer.Ordinal);
        var body = new List<Node>();
        AppendTo(body, reads, "row", new HashSet<string>(), locals);
        return new MethodDefinitionNode(
            helperName,
            new NamedTypeReference("Task"),
            Parameters: [
                new Parameter("db", new TypeReference(dbContextName)),
                new Parameter("row", new TypeReference(VisibleType(watcher.Name))),
                new Parameter("ct", new NamedTypeReference("CancellationToken")),
            ],
            Body: Stmts(body),
            IsStatic: true,
            IsAsync: true,
            AccessModifier: Poly.Introspection.AccessModifier.Private);
    }

    private void AppendTo(List<Node> body, IReadOnlyList<ActionReadNode> children, string rowVariable, HashSet<string> loaded, HashSet<string> locals) {
        var row = new Variable(rowVariable);
        foreach (var child in children) {
            if (loaded.Add(child.Navigation)) {
                var entry = new Invoke(new Member(new Variable("db"), "Entry"), row);
                var nav = new Lambda([new Parameter("e")], new Member(new Variable("e"), child.Navigation));
                var access = new Invoke(new Member(entry, child.IsCollection ? "Collection" : "Reference"), nav);
                body.Add(ConfiguredAwait(new Invoke(new Member(access, "LoadAsync"), new Variable("ct"))));
            }
            if (child.Children.Count == 0)
                continue;
            if (child.IsCollection) {
                var itemName = FreshLocal(locals, rowVariable + child.Navigation + "Item");
                var below = new List<Node>();
                AppendTo(below, child.Children, itemName, new HashSet<string>(), locals);
                body.Add(new ForEachLoop(
                    new Variable(itemName),
                    new Invoke(new Member(new Member(row, child.Navigation), "ToList")),
                    Stmts(below)));
            }
            else {
                var targetName = FreshLocal(locals, rowVariable + child.Navigation);
                var below = new List<Node>();
                AppendTo(below, child.Children, targetName, new HashSet<string>(), locals);
                body.Add(Init(targetName, new Member(row, child.Navigation)));
                body.Add(new IfStatement(
                    new NotEqual(new Variable(targetName), new Constant(null!)),
                    Stmts(below)));
            }
        }
    }

    private string ShadowKeyOf(Entity entity) => DbContextGenerator.PrimaryKeyPropertyName(entity, GetStorageEntity(entity));

    private string PrimaryKeyClrTypeOf(Entity entity) {
        var store = GetStorageEntity(entity);
        return DbContextGenerator.UsesSharedActorKey(entity, store)
            ? store.Columns.First(column => string.Equals(column.Name, entity.Actor!.PrincipalKeyProperty, StringComparison.Ordinal)).ClrTypeName
            : "int";
    }
}
