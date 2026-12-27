using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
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
    }

    /// <summary>The stages a route's effects can move an entity into, and the entities they create. Types and stages, never
    /// instances: conditions are ignored, so it is a superset of what one request does.</summary>
    private sealed class StageMoves {
        public HashSet<(string Entity, string Stage)> Stages { get; } = [];
        public HashSet<string> Created { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Visited { get; } = new(StringComparer.Ordinal);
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
    /// transitions nothing a <c>when</c> watches. The first argument names the watched navigations the route's own effects
    /// reach; the second those only a handler reaches, which the host follows from the watchers it found.
    /// </summary>
    private IEnumerable<Node> RestoreSubscribersCall(StageMoves moves) {
        if (_catalog is null)
            return [];
        var fired = FiredBy(moves);
        if (fired.Count == 0)
            return [];
        var cascade = new StageMoves();
        var handled = new HashSet<StageSubscription>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        for (var pending = fired; pending.Count > 0; pending = FiredBy(cascade).Where(f => !handled.Contains(f.Subscription)).ToList()) {
            foreach (var (watched, subscription) in pending) {
                handled.Add(subscription);
                CollectMoves(watched.Watcher, subscription.Effects, cascade);
            }
        }
        var created = moves.Created.Concat(cascade.Created).ToHashSet(StringComparer.Ordinal);
        var cascaded = FiredBy(cascade);
        // A handler that creates can hand the action a row only the handler reached, so the action's own moves stay in play.
        if (cascade.Created.Count > 0)
            cascaded.AddRange(fired);
        _restoresSubscribers = true;
        return [ConfiguredAwait(new Invoke(
            new Member(new NamedTypeReference($"{_domain.Name}SubscriberLoader"), SubscriberLoaderMethod),
            Db, new Constant(Tokens(fired, created)), new Constant(Tokens(cascaded, created))))];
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
    /// The local function every such route calls. Each round takes the loaded instances of the navigations in play, reads their
    /// stored watchers with one query per navigation, and loads what each new watcher's handlers read. The first round is the
    /// route's own; the rest follow the handlers until a round finds nothing new. Registration is the DbContext's tracked hook
    /// (<see cref="DbContextGenerator"/>), which restores subscribers when EF tracks them; the host owns only what to load.
    /// </summary>
    private TypeDefinitionNode? BuildSubscriberLoaderType(string dbContextName) {
        if (!_restoresSubscribers)
            return null;
        var locals = new HashSet<string>(["db", "moved", "cascaded", "seen", "rounds", "watching", "before", "e", "t", "key"], StringComparer.Ordinal);
        var watching = new Variable("watching");
        var seen = new Variable("seen");
        var rounds = new Variable("rounds");
        Node Round(string method, params Node[] arguments) => new Invoke(new Member(new Variable("rounds"), method), arguments);
        Node SeenCount() => new Member(new Variable("seen"), "Count");
        Node Watching(string token) => new Invoke(new Member(watching, "Contains"), new Constant(token));
        Node FirstSeen(string token, Variable key) =>
            new Invoke(new Member(new Variable("seen"), "Add"), new InterpolatedString([token + " ", ""], [key]));
        Node Tracked(Entity entity) => new Invoke(new Member(new Member(new Variable("db"), "ChangeTracker"), "Entries")) {
            TypeArguments = [new TypeReference(VisibleType(entity.Name))]
        };
        Expression KeyOfEntry(Node entry, Entity entity) => new Member(
            new Invoke(new Member(entry, "Property"), new Constant(ShadowKeyOf(entity))) { TypeArguments = [TypeReference.To(typeof(int))] },
            "CurrentValue");
        Node StoredKey(Node row, Entity entity) =>
            new Invoke(new Member(new TypeReference("Microsoft.EntityFrameworkCore.EF"), "Property"), row, new Constant(ShadowKeyOf(entity))) {
                TypeArguments = [TypeReference.To(typeof(int))]
            };
        Lambda On(string parameter, Func<Variable, Node> body) => new([new Parameter(parameter)], body(new Variable(parameter)));

        var round = new List<Node> {
            Init("watching", new Invoke(new Member(Round("Dequeue"), "Split"), new Constant(','))),
            Init("before", SeenCount()),
        };
        var keys = new Dictionary<WatchedNavigation, string>();
        foreach (var watched in WatchedNavigations) {
            var target = FindEntity(watched.Navigation.TargetEntityName)!;
            var name = FreshLocal(locals, DomainTypeMapping.ToCamelCase(watched.Watcher.Name) + watched.Navigation.PropertyName + "Keys");
            keys[watched] = name;
            var tracked = new Invoke(new Member(Tracked(target), "Select"), On("e", e => KeyOfEntry(e, target)));
            round.Add(Init(name, new Invoke(new Member(new Invoke(new Member(tracked, "Where"),
                On("key", key => new Poly.AbstractSyntax.Nodes.And(Watching(watched.Token), FirstSeen(watched.Token, key)))), "ToList"))));
        }
        foreach (var group in WatchedNavigations.GroupBy(w => w.Watcher)) {
            var watcher = group.Key;
            var type = new TypeReference(VisibleType(watcher.Name));
            var rows = FreshLocal(locals, DomainTypeMapping.ToCamelCase(Pluralizer.Pluralize(watcher.Name)));
            var row = FreshLocal(locals, DomainTypeMapping.ToCamelCase(watcher.Name));
            var trackedWatcherKeys = FreshLocal(locals, DomainTypeMapping.ToCamelCase(watcher.Name) + "TrackedKeys");
            var intList = new NamedTypeReference("List", TypeArguments: [TypeReference.To(typeof(int))]);
            round.Add(Init(trackedWatcherKeys, new Conditional(
                Watching(watcher.Name),
                new Invoke(new Member(new Invoke(new Member(Tracked(watcher), "Select"), On("e", e => KeyOfEntry(e, watcher))), "ToList")),
                new New(intList))));

            var rowParameter = new Variable("e");
            var conditions = new List<Node> {
                new Invoke(new Member(new Variable(trackedWatcherKeys), "Contains"),
                    StoredKey(rowParameter, watcher)),
            };
            foreach (var watched in group) {
                var target = FindEntity(watched.Navigation.TargetEntityName)!;
                Node HasKey(Node key) => new Invoke(new Member(new Variable(keys[watched]), "Contains"), key);
                conditions.Add(watched.Navigation.IsCollection
                    ? new Invoke(new Member(new Member(rowParameter, watched.Navigation.PropertyName), "Any"),
                        On("t", t => HasKey(StoredKey(t, target))))
                    : HasKey(StoredKey(new NullForgiving(new Member(rowParameter, watched.Navigation.PropertyName)), target)));
            }
            Node condition = conditions[0];
            for (var i = 1; i < conditions.Count; i++)
                condition = new Poly.AbstractSyntax.Nodes.Or(condition, conditions[i]);
            var lambda = new Lambda([new Parameter("e")], condition);
            Node query = new Invoke(new Member(new Member(new Variable("db"), Pluralizer.Pluralize(watcher.Name)), "Where"), lambda);
            query = BuildLoadedQuery(query, watcher.Name,
                StructuralChildren(watcher.Name, MaxNavigationDepth(), referencedOnly: true));
            round.Add(Init(rows, ConfiguredAwait(new Invoke(new Member(query, "ToListAsync")))));
            var rowKey = FreshLocal(locals, row + "Key");
            var rowStatements = new List<Node> {
                Init(rowKey, KeyOfEntry(new Invoke(new Member(new Variable("db"), "Entry"), new Variable(row)), watcher)),
                new IfStatement(
                    new Poly.AbstractSyntax.Nodes.Not(FirstSeen(watcher.Name, new Variable(rowKey))),
                    new Block([new ContinueStatement()])),
            };
            // Inverse subscriptions resolve through the inverse navigation and emit no InitializeSubscriptions.
            if (group.Any(w => w.Navigation.InversePropertyName is null))
                rowStatements.Add(new Invoke(new Member(new Variable(row), "InitializeSubscriptions")));
            round.Add(new ForEachLoop(new Variable(row), new Variable(rows), Stmts(rowStatements)));
        }
        round.Add(new IfStatement(new GreaterThan(SeenCount(), new Variable("before")),
            new Block(Round("Enqueue", new Variable("cascaded")))));

        NamedTypeReference TextCollection(string name) => new("System.Collections.Generic." + name, TypeArguments: [TypeReference.To(typeof(string))]);
        var nodes = new List<Node> {
            Init("seen", new New(TextCollection("HashSet"))),
            Init("rounds", new New(TextCollection("Queue"))),
            Round("Enqueue", new Variable("moved")),
            Round("Enqueue", new Variable("cascaded")),
            new WhileLoop(new GreaterThan(new Member(new Variable("rounds"), "Count"), new Constant(0)), Stmts(round)),
        };
        var method = new MethodDefinitionNode(
            SubscriberLoaderMethod,
            new NamedTypeReference("Task"),
            Parameters: [
                new Parameter("db", new TypeReference(dbContextName)),
                new Parameter("moved", TypeReference.To(typeof(string))),
                new Parameter("cascaded", TypeReference.To(typeof(string))),
            ],
            Body: Stmts(nodes),
            IsStatic: true,
            IsAsync: true,
            AccessModifier: Poly.Introspection.AccessModifier.Internal);
        return new TypeDefinitionNode(
            $"{_domain.Name}SubscriberLoader",
            Methods: [method],
            AccessModifier: Poly.Introspection.AccessModifier.Internal) {
            IsStatic = true,
            BlankLineBetweenMembers = true,
        };
    }

    private string ShadowKeyOf(Entity entity) => DbContextGenerator.ShadowKeyName(entity, GetStorageEntity(entity));
}
