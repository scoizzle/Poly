using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Publishes the storage-neutral <see cref="ActionReadPlanMetadata"/>: for each action, policy,
/// create route, subscription and subscription entry, the structural read tree (roots including
/// this/parameters/binders, navigation paths, iteration and cross-domain read facts) without EF
/// include syntax, SQL filters or query-split decisions.
/// </summary>
internal sealed class ActionReadPlanPass : INodeAnalyzer {
    public const string Id = "ActionReadPlanPass";
    public string PassName => Id;

    public IReadOnlyList<Type> Requires => [
        typeof(DomainCatalogMetadata),
        typeof(NavigationPlanMetadata),
        typeof(EntityStructureMetadata),
        typeof(CrossDomainMemberReadMetadata),
        typeof(CrossDomainInvokeMetadata),
        typeof(DomainSubscriptionPlanMetadata),
    ];

    public IReadOnlyList<Type> Produces => [typeof(ActionReadPlanMetadata)];

    public void Analyze(AnalysisContext context, Node node) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(node);
        if (node is not Domain domain)
            return;

        _ = context.RequireMetadata<DomainCatalogMetadata>(domain);
        var navigationPlan = context.RequireModuleMetadata<NavigationPlanMetadata>();
        var subscriptionPlan = context.RequireMetadata<DomainSubscriptionPlanMetadata>(domain);
        var planner = new Planner(context, domain, navigationPlan);

        var actionPlans = new List<ActionReadPlan>();
        var policyPlans = new List<ActionReadPlan>();
        var createPlans = new List<ActionReadPlan>();
        var subscriptionPlans = new List<ActionReadPlan>();
        var entryPlans = new List<ActionReadPlan>();

        foreach (var entity in planner.Entities) {
            _ = context.RequireMetadata<EntityStructureMetadata>(entity);
            foreach (var actionName in entity.Actions
                         .Concat(entity.Stages.SelectMany(stage => stage.Actions))
                         .Select(action => action.Name)
                         .Distinct(StringComparer.Ordinal))
                actionPlans.Add(planner.BuildAction(entity, actionName));

            foreach (var policyName in entity.Policies
                         .Concat(entity.Stages.SelectMany(stage => stage.Policies))
                         .Select(policy => policy.Name)
                         .Distinct(StringComparer.Ordinal))
                policyPlans.Add(planner.BuildPolicy(entity, policyName));

            createPlans.Add(planner.BuildCreate(entity));

            var subscriptions = entity.Subscriptions
                .Concat(entity.Stages.SelectMany(stage => stage.Subscriptions))
                .ToList();
            if (subscriptions.Count > 0) {
                foreach (var relationshipName in subscriptions
                             .Select(subscription => subscription.RelationshipName)
                             .Distinct(StringComparer.Ordinal)) {
                    subscriptionPlans.Add(planner.BuildSubscriptions(
                        entity, relationshipName, subscriptions, includeRelationship: true));
                    subscriptionPlans.Add(planner.BuildSubscriptions(
                        entity, relationshipName, subscriptions, includeRelationship: false));
                }
                subscriptionPlans.Add(planner.BuildSubscriptions(
                    entity, "*", subscriptions, includeRelationship: true));
                subscriptionPlans.Add(planner.BuildSubscriptions(
                    entity, "*", subscriptions, includeRelationship: false));
            }
        }

        foreach (var entry in subscriptionPlan.Entries) {
            if (!string.Equals(entry.ConsumerDomainName, domain.Name, StringComparison.Ordinal))
                continue;
            if (!planner.EntityByName.TryGetValue(entry.ConsumerEntityName, out var consumer))
                continue;
            entryPlans.Add(planner.BuildSubscriptionEntry(consumer, entry));
        }

        var metadata = new ActionReadPlanMetadata(
            actionPlans, policyPlans, createPlans, subscriptionPlans, entryPlans);
        context.SetMetadata(domain, metadata);
        foreach (var entity in planner.Entities) {
            context.SetMetadata(entity, metadata);
            foreach (var policy in entity.Policies.Concat(entity.Stages.SelectMany(stage => stage.Policies)))
                context.SetMetadata(policy, metadata);
            foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions)))
                context.SetMetadata(action, metadata);
        }
    }

    private sealed class Planner {
        private readonly INodeMetadataProvider _analysis;
        private readonly NavigationPlanMetadata _navigationPlan;
        private readonly RelationshipLookupMetadata? _relations;
        private readonly List<Entity> _entities;
        private readonly Dictionary<string, Entity> _entityByName;
        private readonly Dictionary<string, Entity> _entityByPascalName;
        private readonly Dictionary<(string Entity, string Action), int> _actionDepthCache = [];
        private readonly Dictionary<(string Entity, string Name), IReadOnlyList<Action>> _actionsByName = [];
        private readonly Dictionary<(string Entity, string Name), Policy?> _policyByName = [];
        private readonly HashSet<string> _depthVisiting = [];
        private int? _maxNavigationDepth;
        private int? _maxNavigationChainDepth;
        private IReadOnlySet<string>? _referencedNames;

        public Planner(AnalysisContext context, Domain domain, NavigationPlanMetadata navigationPlan) {
            _analysis = context;
            Domain = domain;
            _navigationPlan = navigationPlan;
            _relations = context.GetRelationshipLookup(domain) ?? context.GetRelationshipLookup();
            _entities = domain.Types.OfType<Entity>()
                .GroupBy(entity => entity.Name, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList();
            _entityByName = _entities.ToDictionary(entity => entity.Name, StringComparer.Ordinal);
            _entityByPascalName = _entities.ToDictionary(
                entity => DomainTypeMapping.ToPascalCase(entity.Name), StringComparer.Ordinal);
        }

        public Domain Domain { get; }
        public IReadOnlyList<Entity> Entities => _entities;
        public IReadOnlyDictionary<string, Entity> EntityByName => _entityByName;
        public INodeMetadataProvider Analysis => _analysis;
        public NavigationPlanMetadata NavigationPlan => _navigationPlan;

        public IReadOnlyList<Action> ActionsNamed(string entityName, string actionName) {
            var key = (entityName, actionName);
            if (_actionsByName.TryGetValue(key, out var cached))
                return cached;
            IReadOnlyList<Action> found = _entityByName.TryGetValue(entityName, out var entity)
                ? entity.Actions
                    .Concat(entity.Stages.SelectMany(stage => stage.Actions))
                    .Where(action => string.Equals(action.Name, actionName, StringComparison.Ordinal))
                    .ToList()
                : [];
            _actionsByName[key] = found;
            return found;
        }

        public Policy? FindPolicyDefinition(Entity entity, string policyName) {
            var key = (entity.Name, policyName);
            if (_policyByName.TryGetValue(key, out var cached))
                return cached;
            var found = entity.Policies
                .Concat(entity.Stages.SelectMany(stage => stage.Policies))
                .FirstOrDefault(candidate => string.Equals(candidate.Name, policyName, StringComparison.Ordinal));
            _policyByName[key] = found;
            return found;
        }

        public ActionReadPlan BuildAction(Entity entity, string actionName) =>
            new Builder(this, entity).BuildAction(actionName);

        public ActionReadPlan BuildPolicy(Entity entity, string policyName) {
            var plan = new Builder(this, entity).BuildPolicy(policyName);
            var policy = entity.Policies
                .Concat(entity.Stages.SelectMany(stage => stage.Policies))
                .FirstOrDefault(candidate => string.Equals(candidate.Name, policyName, StringComparison.Ordinal));
            return plan with { Policy = policy };
        }

        public ActionReadPlan BuildCreate(Entity entity) =>
            new Builder(this, entity).BuildCreate();

        public ActionReadPlan BuildSubscriptions(
            Entity watcher, string relationshipName, IReadOnlyList<StageSubscription> subscriptions, bool includeRelationship) =>
            new Builder(this, watcher).BuildSubscriptions(
                relationshipName,
                relationshipName == "*"
                    ? subscriptions
                    : subscriptions.Where(subscription =>
                        string.Equals(subscription.RelationshipName, relationshipName, StringComparison.Ordinal)),
                includeRelationship);

        public ActionReadPlan BuildSubscriptionEntry(Entity consumer, SubscriptionPlanEntry entry) =>
            new Builder(this, consumer).BuildSubscriptionEntry(entry);

        public Entity? FindEntity(string name) =>
            _entityByName.TryGetValue(name, out var entity) ? entity : null;

        public bool TryGetEffectiveProperty(Entity entity, string name, out Property property) =>
            DirectRelationshipFacts.TryGetProperty(Domain, entity, name, _analysis, out property);

        public Relationship? FindNavigation(Entity entity, string relationshipName) {
            foreach (var candidate in entity.Navigations) {
                if (string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal))
                    return candidate;
            }
            var pascal = DomainTypeMapping.ToPascalCase(relationshipName);
            foreach (var candidate in entity.Navigations) {
                if (string.Equals(DomainTypeMapping.ToPascalCase(candidate.Name), pascal, StringComparison.Ordinal))
                    return candidate;
            }
            return null;
        }

        public bool IsEmitted(string entityName, Relationship relationship) =>
            _navigationPlan.IsEmitted(entityName, relationship.Name);

        public bool TryRelationship(string entityName, string relationshipName, out Relationship? relationship) {
            if (_relations is not null && _relations.TryGetRelationship(entityName, relationshipName, out relationship))
                return true;
            relationship = null;
            return false;
        }

        public string? RelationshipTarget(string entityName, string relationshipName) {
            if (TryRelationship(entityName, relationshipName, out var relationship) && relationship is not null)
                return relationship.Target.TypeName;
            if (FindEntity(entityName) is { } entity
                && FindNavigation(entity, relationshipName) is { } navigation)
                return navigation.Target.TypeName;
            return null;
        }

        public IReadOnlySet<string> ReferencedNavigationNames() {
            if (_referencedNames is not null)
                return _referencedNames;
            var names = new HashSet<string>(StringComparer.Ordinal);
            void Add(string? name) {
                if (!string.IsNullOrEmpty(name))
                    names.Add(DomainTypeMapping.ToPascalCase(name));
            }
            void Walk(Node node) {
                switch (node) {
                    case RelationshipNavigation navigation:
                        Add(navigation.RelationshipName);
                        break;
                    case OwnedAccess owned:
                        Add(owned.OwnedName);
                        break;
                    case AnyExpr any:
                        Add(any.RelationshipName);
                        break;
                    case AllExpr all:
                        Add(all.RelationshipName);
                        break;
                    case NoneExpr none:
                        Add(none.RelationshipName);
                        break;
                    case CountExpr count:
                        Add(count.RelationshipName);
                        break;
                    case SumExpr sum:
                        Add(sum.RelationshipName);
                        break;
                    case StageSubscription subscription:
                        Add(subscription.RelationshipName);
                        break;
                    case ForEachEffect forEach:
                        Add(forEach.RelationshipName);
                        break;
                    case ForEachInvokeEffect forEachInvoke:
                        Add(forEachInvoke.RelationshipName);
                        break;
                    case InvokeActionEffect invoke:
                        Add(invoke.TargetRelationship);
                        break;
                    case LinkEffect link:
                        Add(link.RelationshipName);
                        break;
                    case UnlinkEffect unlink:
                        Add(unlink.RelationshipName);
                        break;
                    case CreateEntityInstance create:
                        Add(create.RelationshipName);
                        break;
                    case CreateEntityInRelationshipEffect createIn:
                        Add(createIn.RelationshipName);
                        break;
                }
                foreach (var child in node.Children)
                    Walk(child);
            }
            Walk(Domain);
            _referencedNames = names;
            return names;
        }

        public IReadOnlyList<ActionReadNode> StructuralChildren(string entityName, int maxDepth) {
            if (!_entityByName.ContainsKey(entityName) || maxDepth <= 0)
                return [];
            return StructuralChildrenAt(entityName, maxDepth, referencedOnly: false, depth: 0);
        }

        private List<ActionReadNode> StructuralChildrenAt(
            string entityName, int maxDepth, bool referencedOnly, int depth) {
            if (!_entityByName.TryGetValue(entityName, out var entity) || depth >= maxDepth)
                return [];
            var nodes = new List<ActionReadNode>();
            foreach (var navigation in entity.Navigations
                         .Where(relationship => !DirectRelationshipFacts.IsCrossDomain(Domain, relationship))
                         .OrderBy(relationship => IsCollection(relationship) ? 0 : 1)) {
                if (!IsEmitted(entityName, navigation))
                    continue;
                var target = navigation.Target.TypeName;
                if (!_entityByName.ContainsKey(target))
                    continue;
                var propertyName = DomainTypeMapping.ToPascalCase(navigation.Name);
                if (referencedOnly && !ReferencedNavigationNames().Contains(propertyName))
                    continue;
                var children = StructuralChildrenAt(target, maxDepth, referencedOnly, depth + 1);
                nodes.Add(new ActionReadNode(
                    propertyName,
                    IsCollection(navigation),
                    target,
                    children,
                    IsCollection(navigation) && children.Count > 0,
                    []));
            }
            return nodes;
        }

        public static bool IsCollection(Relationship relationship) =>
            relationship.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;

        public int MaxNavigationDepth() {
            if (_maxNavigationDepth is not null)
                return _maxNavigationDepth.Value;
            var max = Math.Max(1, MaxNavigationChainDepth());
            foreach (var entity in _entities) {
                foreach (var action in entity.Actions)
                    max = Math.Max(max, ActionDepth(entity.Name, action.Name));
                foreach (var stage in entity.Stages) {
                    foreach (var action in stage.Actions)
                        max = Math.Max(max, ActionDepth(entity.Name, action.Name));
                    max = Math.Max(max, GuardedEffectListDepth(entity.Name, stage.OnEntryEffects, $"stage:{entity.Name}:{stage.Name}:entry"));
                    max = Math.Max(max, GuardedEffectListDepth(entity.Name, stage.OnExitEffects, $"stage:{entity.Name}:{stage.Name}:exit"));
                    foreach (var subscription in stage.Subscriptions)
                        max = Math.Max(max, SubscriptionDepth(entity.Name, subscription));
                }
                foreach (var subscription in entity.Subscriptions)
                    max = Math.Max(max, SubscriptionDepth(entity.Name, subscription));
            }
            _maxNavigationDepth = max;
            return max;
        }

        private int ActionDepth(string entityName, string actionName) {
            var key = (entityName, actionName);
            if (_actionDepthCache.TryGetValue(key, out var cached))
                return cached;
            var visitKey = $"action:{entityName}:{actionName}";
            if (!_depthVisiting.Add(visitKey))
                return 0;
            try {
                var max = Math.Max(1, MaxNavigationChainDepth());
                if (FindEntity(entityName) is not null) {
                    foreach (var action in ActionsNamed(entityName, actionName))
                        max = Math.Max(max, EffectListDepth(entityName, action.Effects));
                }
                _actionDepthCache[key] = max;
                return max;
            }
            finally {
                _depthVisiting.Remove(visitKey);
            }
        }

        private int SubscriptionDepth(string entityName, StageSubscription subscription) =>
            Math.Max(MaxNavigationChainDepth(), 1 + EffectListDepth(entityName, subscription.Effects));

        private int GuardedEffectListDepth(
            string entityName, IReadOnlyList<Effect> effects, string key,
            IReadOnlyDictionary<string, string>? binders = null) {
            if (!_depthVisiting.Add(key))
                return 0;
            try {
                return EffectListDepth(entityName, effects, binders);
            }
            finally {
                _depthVisiting.Remove(key);
            }
        }

        private int EffectListDepth(
            string entityName, IReadOnlyList<Effect> effects,
            IReadOnlyDictionary<string, string>? binders = null) {
            var max = 0;
            foreach (var effect in effects)
                max = Math.Max(max, EffectDepth(entityName, effect, binders));
            return max;
        }

        private int EffectDepth(
            string entityName, Effect effect,
            IReadOnlyDictionary<string, string>? binders = null) {
            var expressionDepth = Math.Max(1, MaxNavigationChainDepth());
            switch (effect) {
                case CompositeEffect composite:
                    return Math.Max(expressionDepth, EffectListDepth(entityName, composite.Effects, binders));
                case ConditionalEffect conditional:
                    return Math.Max(expressionDepth, Math.Max(
                        EffectListDepth(entityName, conditional.ThenEffects, binders),
                        conditional.ElseEffects is null ? 0 : EffectListDepth(entityName, conditional.ElseEffects, binders)));
                case ForEachEffect forEach:
                    if (RelationshipTarget(entityName, forEach.RelationshipName) is not { } forEachTarget)
                        return expressionDepth;
                    var bodyBinders = new Dictionary<string, string>(
                        binders ?? new Dictionary<string, string>(StringComparer.Ordinal),
                        StringComparer.Ordinal) {
                        [forEach.BinderName] = forEachTarget,
                    };
                    return Math.Max(expressionDepth,
                        1 + Math.Max(expressionDepth, EffectListDepth(forEachTarget, forEach.Body, bodyBinders)));
                case ForEachInvokeEffect forEachInvoke:
                    return RelationshipTarget(entityName, forEachInvoke.RelationshipName) is { } fanTarget
                        ? Math.Max(expressionDepth, 1 + Math.Max(expressionDepth, ActionDepth(fanTarget, forEachInvoke.ActionName)))
                        : expressionDepth;
                case InvokeActionEffect { TargetRelationship: null } sameEntityInvoke:
                    return Math.Max(expressionDepth, ActionDepth(entityName, sameEntityInvoke.ActionName));
                case InvokeActionEffect crossDomainInvoke when _analysis.GetMetadata<CrossDomainInvokeMetadata>(crossDomainInvoke) is not null:
                    return expressionDepth;
                case InvokeActionEffect binderInvoke when binderInvoke.TargetRelationship is not null
                    && binders is not null
                    && binders.TryGetValue(binderInvoke.TargetRelationship, out var binderTarget):
                    return Math.Max(expressionDepth, ActionDepth(binderTarget, binderInvoke.ActionName));
                case InvokeActionEffect crossInvoke:
                    return RelationshipTarget(entityName, crossInvoke.TargetRelationship!) is { } invokeTarget
                        ? Math.Max(expressionDepth, 1 + ActionDepth(invokeTarget, crossInvoke.ActionName))
                        : expressionDepth;
                case StageTransitionEffect transition:
                    return TransitionDepth(entityName, transition.TargetStage.StageName, expressionDepth);
                case LinkEffect:
                case UnlinkEffect:
                    return Math.Max(expressionDepth, 1);
                case CreateEntityInstance create:
                    var createDepth = Math.Max(expressionDepth, InitialStageDepth(create.Type.TypeName));
                    return Math.Max(expressionDepth, create.RelationshipName is null ? createDepth : 1 + createDepth);
                case CreateEntityInRelationshipEffect createIn:
                    var createInTarget = RelationshipTarget(entityName, createIn.RelationshipName)
                        ?? createIn.ResolvedTargetType?.TypeName;
                    var createdDepth = createInTarget is null ? 0 : InitialStageDepth(createInTarget);
                    return Math.Max(expressionDepth, 1 + Math.Max(expressionDepth, createdDepth));
                case AssignEffect:
                    return expressionDepth;
                default:
                    var childMax = expressionDepth;
                    foreach (var child in effect.Children) {
                        if (child is Effect nested)
                            childMax = Math.Max(childMax, EffectDepth(entityName, nested, binders));
                    }
                    return childMax;
            }
        }

        private int TransitionDepth(string entityName, string targetStageName, int expressionDepth) {
            var max = expressionDepth;
            if (FindEntity(entityName) is not { } entity)
                return max;
            foreach (var stage in entity.Stages) {
                max = Math.Max(max, GuardedEffectListDepth(
                    entityName, stage.OnExitEffects, $"stage:{entityName}:{stage.Name}:exit"));
                if (string.Equals(stage.Name, targetStageName, StringComparison.Ordinal))
                    max = Math.Max(max, GuardedEffectListDepth(
                        entityName, stage.OnEntryEffects, $"stage:{entityName}:{stage.Name}:entry"));
            }
            return max;
        }

        private int InitialStageDepth(string entityName) {
            if (FindEntity(entityName) is not { InitialStage: { } stage } entity)
                return 0;
            return GuardedEffectListDepth(
                entityName, stage.OnEntryEffects, $"stage:{entity.Name}:{stage.Name}:entry");
        }

        private int MaxNavigationChainDepth() {
            if (_maxNavigationChainDepth is null)
                _maxNavigationChainDepth = ComputeMaxNavigationChainDepth(Domain);
            return _maxNavigationChainDepth.Value;
        }

        private static int ComputeMaxNavigationChainDepth(Domain domain) {
            var max = 1;
            void Walk(Node node) {
                if (node is DomainExpression expression)
                    max = Math.Max(max, NavigationChainDepth(expression));
                foreach (var child in node.Children)
                    Walk(child);
            }
            Walk(domain);
            return max;
        }

        private static int NavigationChainDepth(DomainExpression expression) {
            static int Nested(Node node) => node is DomainExpression nested
                ? NavigationChainDepth(nested)
                : node.Children.Select(Nested).DefaultIfEmpty(0).Max();
            static int ChildrenDepth(Node node) =>
                node.Children.Select(Nested).DefaultIfEmpty(0).Max();

            return expression switch {
                RelationshipNavigation navigation => 1 + Nested(navigation.TargetProperty),
                OwnedAccess owned => 1 + Nested(owned.Inner),
                AnyExpr any => 1 + Nested(any.Body),
                AllExpr all => 1 + Nested(all.Body),
                NoneExpr none => 1 + Nested(none.Body),
                CountExpr count => 1 + (count.Body is null ? 0 : Nested(count.Body)),
                SumExpr => 1,
                _ => ChildrenDepth(expression),
            };
        }

        private sealed class Builder {
            private readonly Planner _planner;
            private readonly Domain _domain;
            private readonly Entity _entity;
            private readonly Dictionary<string, Entity> _entities;
            private readonly Dictionary<string, MutableRoot> _roots = new(StringComparer.Ordinal);
            private readonly Dictionary<string, ScanContext> _binders = new(StringComparer.Ordinal);
            private readonly HashSet<(string Entity, string Action, string Path, bool Guard, bool Effect)> _actions = [];
            private readonly HashSet<(string Entity, string Policy, string Path, bool Guard, bool Effect)> _policies = [];
            private readonly HashSet<(string Target, string Stage, string Subscriber, string Relationship)> _subscriptions = [];
            private readonly HashSet<(string Entity, string Action)> _activeActions = [];
            private readonly HashSet<(string Entity, string Policy)> _activePolicies = [];
            private readonly HashSet<(string Entity, string Stage, bool Entry)> _activeStageEffects = [];
            private readonly List<ActionReadCrossDomainAccess> _crossDomain = [];
            private readonly Dictionary<string, ActionReadBinding> _bindings = new(StringComparer.Ordinal);
            private readonly List<DomainExpression> _guardPath = [];
            private readonly List<DomainExpression> _effectPath = [];
            private readonly List<DomainExpression> _decidedPath = [];
            private bool _ignoringGuardTerms;
            private bool _ignoringEffectConditionTerms;

            public Builder(Planner planner, Entity entity) {
                _planner = planner;
                _domain = planner.Domain;
                _entity = entity;
                _entities = planner.EntityByName.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            }

            public ActionReadPlan BuildAction(string actionName) {
                var root = Root("this", _entity.Name);
                var ctx = new ScanContext(root, null, _entity.Name, "this");
                var actions = _planner.ActionsNamed(_entity.Name, actionName);
                foreach (var action in actions) {
                    var parameterRoots = new Dictionary<string, ScanContext>(StringComparer.Ordinal);
                    foreach (var parameter in action.Parameters) {
                        if (!_entities.TryGetValue(parameter.Type.TypeName, out var parameterEntity))
                            continue;
                        var parameterRoot = Root(parameter.Name, parameterEntity.Name);
                        parameterRoots[parameter.Name] = new ScanContext(parameterRoot, null, parameterEntity.Name, parameter.Name);
                    }
                    foreach (var (name, parameterCtx) in parameterRoots) {
                        _binders[name] = parameterCtx;
                        AddBinding(name, parameterCtx.Entity, parameterCtx.Path, parameterCtx);
                    }
                    try {
                        _ignoringGuardTerms = true;
                        try {
                            foreach (var policy in action.Policies)
                                ScanPolicyExpression(_entity, policy, ctx);
                        }
                        finally {
                            _ignoringGuardTerms = false;
                        }
                        ScanEffects(_entity, action.Effects, ctx);
                        _ignoringGuardTerms = true;
                        try {
                            foreach (var stage in _entity.Stages)
                                foreach (var policy in stage.Policies)
                                    ScanPolicyExpression(_entity, policy, ctx);
                        }
                        finally {
                            _ignoringGuardTerms = false;
                        }
                    }
                    finally {
                        foreach (var name in parameterRoots.Keys)
                            _binders.Remove(name);
                    }
                }
                return Build(ActionReadPlanKind.Action, actionName, includeRelationship: true);
            }

            public ActionReadPlan BuildPolicy(string policyName) {
                var root = Root("this", _entity.Name);
                var ctx = new ScanContext(root, null, _entity.Name, "this");
                foreach (var policy in _entity.Policies
                             .Concat(_entity.Stages.SelectMany(stage => stage.Policies))
                             .Where(policy => string.Equals(policy.Name, policyName, StringComparison.Ordinal))) {
                    ScanPolicy(_entity, policy, ctx);
                }
                return Build(ActionReadPlanKind.Policy, policyName, includeRelationship: true);
            }

            public ActionReadPlan BuildCreate() {
                var metadata = _planner.Analysis.RequireMetadata<EntityStructureMetadata>(_entity);
                var slots = metadata.CreateSlots.Where(IsRequiredLink).ToList();
                var roots = new List<ActionReadRoot> { new("this", _entity.Name, []) };
                var createDepth = Math.Max(2, _planner.MaxNavigationDepth());
                foreach (var slot in slots) {
                    var parameter = DomainTypeMapping.ToCamelCase(slot.Name);
                    roots.Add(new ActionReadRoot(
                        parameter,
                        slot.Type.TypeName,
                        _planner.StructuralChildren(slot.Type.TypeName, createDepth)));
                }
                return new ActionReadPlan(
                    ActionReadPlanKind.Create,
                    _entity.Name,
                    "Create",
                    roots,
                    [],
                    []);
            }

            public ActionReadPlan BuildSubscriptions(
                string relationshipName,
                IEnumerable<StageSubscription> subscriptions,
                bool includeRelationship) {
                var root = Root("this", _entity.Name);
                var ctx = new ScanContext(root, null, _entity.Name, "this");
                foreach (var subscription in subscriptions)
                    AddSubscription(_entity, subscription, ctx, includeRelationship);
                return Build(ActionReadPlanKind.Subscription, relationshipName, includeRelationship);
            }

            public ActionReadPlan BuildSubscriptionEntry(SubscriptionPlanEntry entry) {
                var root = Root("this", _entity.Name);
                var ctx = new ScanContext(root, null, _entity.Name, "this");
                AddSubscriptionEntry(_entity, entry, ctx);
                return Build(ActionReadPlanKind.SubscriptionEntry, "subscription", includeRelationship: true) with {
                    SubscriptionEntry = entry,
                };
            }

            private static bool IsRequiredLink(CreateSlot slot) =>
                slot is { Shape: CreateSlotShape.Reference, Kind: CreateSlotKind.Required };

            private ActionReadPlan Build(ActionReadPlanKind kind, string name, bool includeRelationship) {
                var roots = _roots.Values
                    .Where(root => kind is ActionReadPlanKind.Action or ActionReadPlanKind.Create
                        or ActionReadPlanKind.Policy
                        || string.Equals(root.Name, "this", StringComparison.Ordinal))
                    .Select(root => new ActionReadRoot(
                        root.Name,
                        root.Entity,
                        [.. root.Children.Select(ToNode)]))
                    .ToList();
                var bindings = _bindings.Values.ToList();
                var crossDomain = _crossDomain.ToList();
                return new ActionReadPlan(kind, _entity.Name, name, roots, crossDomain, bindings) {
                    IncludeRelationship = includeRelationship,
                };
            }

            private static ActionReadNode ToNode(MutableBranch branch) => new(
                branch.Navigation,
                branch.IsCollection,
                branch.TargetEntity,
                [.. branch.Children.Select(ToNode)],
                branch.IsCollection && branch.Children.Count > 0,
                [.. branch.Requirements]);

            private MutableRoot Root(string name, string entityName) {
                if (!_roots.TryGetValue(name, out var root))
                    _roots[name] = root = new MutableRoot(name, entityName);
                return root;
            }

            private void AddBinding(string name, string entity, string path, ScanContext ctx) {
                _bindings.TryAdd(name, new ActionReadBinding(name, entity, path));
                _ = ctx;
            }

            private void AddSubscription(Entity watcher, StageSubscription subscription, ScanContext ctx, bool includeRelationship) {
                var peerEntity = ChildEntity(ctx, subscription.RelationshipName);
                if (includeRelationship)
                    TryAddNavigation(ctx, subscription.RelationshipName, out _);
                var peerBinding = subscription.PeerBinding;
                var hasPeer = !string.IsNullOrEmpty(peerBinding);
                ScanContext? previousPeer = null;
                if (hasPeer) {
                    var peerRoot = Root("__peer", peerEntity);
                    _binders.TryGetValue(peerBinding!, out previousPeer);
                    _binders[peerBinding!] = new ScanContext(peerRoot, null, peerEntity, "__peer");
                    AddBinding(peerBinding!, peerEntity, "__peer", _binders[peerBinding!]);
                }
                try {
                    ScanEffects(watcher, subscription.Effects, ctx);
                }
                finally {
                    if (hasPeer) {
                        if (previousPeer is { } previous)
                            _binders[peerBinding!] = previous;
                        else
                            _binders.Remove(peerBinding!);
                    }
                }
            }

            private void AddSubscriptionEntry(Entity consumer, SubscriptionPlanEntry entry, ScanContext ctx) {
                var boundKeys = new List<string>();
                if (entry.PeerBinding is { Length: > 0 } peerBinding)
                    boundKeys.Add(peerBinding);
                if (entry.RelationshipName is { Length: > 0 } relationshipName
                    && !_entities.ContainsKey(entry.ProducerEntityName))
                    boundKeys.Add(relationshipName);
                var peerRoot = Root("__peer", entry.ProducerEntityName);
                var previous = new Dictionary<string, ScanContext?>(StringComparer.Ordinal);
                foreach (var key in boundKeys.Distinct(StringComparer.Ordinal)) {
                    previous[key] = _binders.TryGetValue(key, out var old) ? old : null;
                    _binders[key] = new ScanContext(peerRoot, null, entry.ProducerEntityName, "__peer");
                    AddBinding(key, entry.ProducerEntityName, "__peer", _binders[key]);
                }
                try {
                    ScanEffects(consumer, entry.Effects, ctx);
                }
                finally {
                    foreach (var (key, old) in previous) {
                        if (old is { } existing)
                            _binders[key] = existing;
                        else
                            _binders.Remove(key);
                    }
                }
            }

            private void ScanPolicyExpression(Entity owner, Policy policy, ScanContext ctx) {
                var name = policy.Name;
                if (PolicyNegation.TryGetNegated(name, out var real))
                    name = real;
                if (_entities.TryGetValue(owner.Name, out var ownerEntity)) {
                    var definition = _planner.FindPolicyDefinition(ownerEntity, name) ?? policy;
                    ScanPolicy(ownerEntity, definition, ctx);
                }
            }

            private void ScanPolicy(Entity owner, Policy policy, ScanContext ctx) {
                var activeKey = (owner.Name, policy.Name);
                if (!_activePolicies.Add(activeKey))
                    return;
                try {
                    var key = (owner.Name, policy.Name, ctx.Path, _ignoringGuardTerms, _ignoringEffectConditionTerms);
                    if (!_policies.Add(key))
                        return;
                    var policyCtx = ctx with { Entity = owner.Name };
                    ScanExpression(owner, policy.Expression, policyCtx);
                }
                finally {
                    _activePolicies.Remove(activeKey);
                }
            }

            private void ScanExpression(Entity scope, DomainExpression expression, ScanContext ctx) {
                if (_planner.Analysis.GetMetadata<CrossDomainMemberReadMetadata>(expression) is { } cross) {
                    AddCrossDomain(new ActionReadCrossDomainAccess(
                        ActionReadCrossDomainKind.MemberRead,
                        cross.Target.Entity,
                        cross.Target,
                        cross.PolicyName,
                        null,
                        expression,
                        null));
                    return;
                }
                _decidedPath.Add(expression);
                var guardPushed = _ignoringGuardTerms;
                var effectPushed = _ignoringEffectConditionTerms;
                if (guardPushed)
                    _guardPath.Add(expression);
                if (effectPushed)
                    _effectPath.Add(expression);
                try {
                    switch (expression) {
                        case PropertyAccess property: {
                                if (scope.Navigations.Any(n => string.Equals(n.Name, property.Name, StringComparison.Ordinal))) {
                                    TryAddNavigation(ctx, property.Name, out _);
                                    return;
                                }
                                if (_planner.TryGetEffectiveProperty(scope, property.Name, out _))
                                    return;
                                var policy = _planner.FindPolicyDefinition(scope, property.Name);
                                if (policy is not null)
                                    ScanPolicy(scope, policy, ctx);
                                return;
                            }
                        case RelationshipNavigation navigation: {
                                if (_binders.TryGetValue(navigation.RelationshipName, out var bound)) {
                                    ScanExpression(scope, navigation.TargetProperty, bound);
                                    return;
                                }
                                if (TryAddNavigation(ctx, navigation.RelationshipName, out var child))
                                    ScanExpression(EntityOf(ChildEntity(ctx, navigation.RelationshipName)), navigation.TargetProperty, child);
                                else
                                    ScanExpression(scope, navigation.TargetProperty, ctx);
                                return;
                            }
                        case OwnedAccess owned: {
                                if (TryAddNavigation(ctx, owned.OwnedName, out var child))
                                    ScanExpression(EntityOf(ChildEntity(ctx, owned.OwnedName)), owned.Inner, child);
                                else
                                    ScanExpression(scope, owned.Inner, ctx);
                                return;
                            }
                        case AnyExpr any: {
                                if (TryAddNavigation(ctx, any.RelationshipName, out var child))
                                    ScanExpression(EntityOf(ChildEntity(ctx, any.RelationshipName)), any.Body, child);
                                return;
                            }
                        case AllExpr all: {
                                if (TryAddNavigation(ctx, all.RelationshipName, out var child))
                                    ScanExpression(EntityOf(ChildEntity(ctx, all.RelationshipName)), all.Body, child);
                                return;
                            }
                        case NoneExpr none: {
                                if (TryAddNavigation(ctx, none.RelationshipName, out var child))
                                    ScanExpression(EntityOf(ChildEntity(ctx, none.RelationshipName)), none.Body, child);
                                return;
                            }
                        case CountExpr count: {
                                if (TryAddNavigation(ctx, count.RelationshipName, out var child) && count.Body is not null)
                                    ScanExpression(EntityOf(ChildEntity(ctx, count.RelationshipName)), count.Body, child);
                                return;
                            }
                        case SumExpr sum: {
                                TryAddNavigation(ctx, sum.RelationshipName, out _);
                                return;
                            }
                        case Exists exists:
                            ScanExpression(scope, exists.Target, ctx);
                            return;
                        case NotExists notExists:
                            ScanExpression(scope, notExists.Target, ctx);
                            return;
                        default:
                            foreach (var child in expression.Children.OfType<DomainExpression>())
                                ScanExpression(scope, child, ctx);
                            return;
                    }
                }
                finally {
                    _decidedPath.RemoveAt(_decidedPath.Count - 1);
                    if (guardPushed)
                        _guardPath.RemoveAt(_guardPath.Count - 1);
                    if (effectPushed)
                        _effectPath.RemoveAt(_effectPath.Count - 1);
                }
            }

            private void ScanEffects(Entity entity, IEnumerable<Effect> effects, ScanContext ctx) {
                foreach (var effect in effects) {
                    switch (effect) {
                        case AssignEffect assign:
                            ScanExpression(entity, assign.Value, ctx);
                            ScanExpression(entity, assign.Target, ctx);
                            break;
                        case CompositeEffect composite:
                            ScanEffects(entity, composite.Effects, ctx);
                            break;
                        case ConditionalEffect conditional:
                            _ignoringEffectConditionTerms = ReferenceEquals(entity, _entity);
                            try {
                                ScanExpression(entity, conditional.Condition, ctx);
                            }
                            finally {
                                _ignoringEffectConditionTerms = false;
                            }
                            ScanEffects(entity, conditional.ThenEffects, ctx);
                            if (conditional.ElseEffects is { Count: > 0 } otherwise)
                                ScanEffects(entity, otherwise, ctx);
                            break;
                        case ForEachEffect forEach:
                            if (TryAddNavigation(ctx, forEach.RelationshipName, out var forEachChild)) {
                                var targetName = ChildEntity(ctx, forEach.RelationshipName);
                                var previous = _binders.TryGetValue(forEach.BinderName, out var old) ? old : (ScanContext?)null;
                                var binder = forEachChild with { Entity = targetName };
                                _binders[forEach.BinderName] = binder;
                                AddBinding(forEach.BinderName, targetName, forEachChild.Path, binder);
                                try {
                                    if (forEach.Where is not null)
                                        ScanExpression(entity, forEach.Where, ctx);
                                    ScanEffects(entity, forEach.Body, ctx);
                                }
                                finally {
                                    if (previous is { } p) _binders[forEach.BinderName] = p;
                                    else _binders.Remove(forEach.BinderName);
                                }
                            }
                            break;
                        case ForEachInvokeEffect forEachInvoke:
                            if (TryAddNavigation(ctx, forEachInvoke.RelationshipName, out var invokeChild)) {
                                var targetName = ChildEntity(ctx, forEachInvoke.RelationshipName);
                                if (forEachInvoke.Predicate is ForEachNamedPolicy named
                                    && _entities.TryGetValue(targetName, out var targetEntity)) {
                                    var policy = targetEntity.Policies.FirstOrDefault(candidate =>
                                        string.Equals(candidate.Name, named.PolicyName, StringComparison.Ordinal));
                                    if (policy is not null)
                                        ScanPolicy(targetEntity, policy, invokeChild with { Entity = targetName });
                                }
                                var previous = _binders.TryGetValue(forEachInvoke.BinderName, out var old) ? old : (ScanContext?)null;
                                var binder = invokeChild with { Entity = targetName };
                                _binders[forEachInvoke.BinderName] = binder;
                                AddBinding(forEachInvoke.BinderName, targetName, invokeChild.Path, binder);
                                try {
                                    foreach (var binding in forEachInvoke.ParameterBindings)
                                        ScanExpression(entity, binding.Expression, ctx);
                                }
                                finally {
                                    if (previous is { } p) _binders[forEachInvoke.BinderName] = p;
                                    else _binders.Remove(forEachInvoke.BinderName);
                                }
                                ScanInvokedAction(entity, targetName, forEachInvoke.ActionName, invokeChild with { Entity = targetName });
                            }
                            break;
                        case InvokeActionEffect invoke:
                            foreach (var binding in invoke.ParameterBindings)
                                ScanExpression(entity, binding.Expression, ctx);
                            if (_planner.Analysis.GetMetadata<CrossDomainInvokeMetadata>(invoke) is { } cross) {
                                AddCrossDomain(new ActionReadCrossDomainAccess(
                                    ActionReadCrossDomainKind.Invoke,
                                    cross.Target.Entity,
                                    cross.Target,
                                    null,
                                    cross.Action.Name,
                                    null,
                                    invoke));
                                break;
                            }
                            if (invoke.TargetRelationship is null) {
                                ScanInvokedAction(entity, ctx.Entity, invoke.ActionName, ctx);
                            }
                            else if (_binders.TryGetValue(invoke.TargetRelationship, out var bound)) {
                                ScanInvokedAction(_entity, bound.Entity, invoke.ActionName, bound);
                            }
                            else if (TryAddNavigation(ctx, invoke.TargetRelationship, out var invokeTarget)) {
                                var targetName = ChildEntity(ctx, invoke.TargetRelationship);
                                ScanInvokedAction(entity, targetName, invoke.ActionName, invokeTarget with { Entity = targetName });
                            }
                            break;
                        case StageTransitionEffect transition:
                            if (_entities.TryGetValue(ctx.Entity, out var transitionEntity)) {
                                foreach (var stage in transitionEntity.Stages) {
                                    if (string.Equals(stage.Name, transition.TargetStage.StageName, StringComparison.Ordinal)) {
                                        if (_activeStageEffects.Add((transitionEntity.Name, stage.Name, true))) {
                                            try {
                                                foreach (var entryEffect in stage.OnEntryEffects)
                                                    ScanSingleEffect(transitionEntity, entryEffect, ctx);
                                            }
                                            finally {
                                                _activeStageEffects.Remove((transitionEntity.Name, stage.Name, true));
                                            }
                                        }
                                        foreach (var policy in stage.Policies)
                                            ScanPolicy(transitionEntity, policy, ctx);
                                    }
                                    if (_activeStageEffects.Add((transitionEntity.Name, stage.Name, false))) {
                                        try {
                                            foreach (var exitEffect in stage.OnExitEffects)
                                                ScanSingleEffect(transitionEntity, exitEffect, ctx);
                                        }
                                        finally {
                                            _activeStageEffects.Remove((transitionEntity.Name, stage.Name, false));
                                        }
                                    }
                                }
                                ScanTransitionSubscriptions(transitionEntity, transition.TargetStage.StageName, ctx);
                            }
                            break;
                        case CreateEntityInstance create:
                            foreach (var binding in create.Initializers)
                                ScanExpression(entity, binding.Expression, ctx);
                            ScanCreatedEntity(create.Type.TypeName, ctx);
                            break;
                        case CreateEntityInRelationshipEffect createIn:
                            foreach (var binding in createIn.Initializers)
                                ScanExpression(entity, binding.Expression, ctx);
                            if (!IsCollectionNavigation(ctx.Entity, createIn.RelationshipName))
                                TryAddNavigation(ctx, createIn.RelationshipName, out _);
                            if (createIn.ResolvedTargetType is { } createdType)
                                ScanCreatedEntity(createdType.TypeName, ctx);
                            break;
                        case LinkEffect link:
                            ScanExpression(entity, link.Target, ctx);
                            break;
                        case UnlinkEffect unlink:
                            ScanExpression(entity, unlink.Target, ctx);
                            break;
                    }
                }
            }

            private void ScanTransitionSubscriptions(Entity target, string stageName, ScanContext targetCtx) {
                foreach (var subscriber in _entities.Values) {
                    foreach (var subscription in subscriber.Subscriptions
                                 .Concat(subscriber.Stages.SelectMany(stage => stage.Subscriptions))) {
                        if (!subscription.StageNames.Contains(stageName, StringComparer.Ordinal))
                            continue;
                        var nav = _planner.FindNavigation(subscriber, subscription.RelationshipName);
                        if (nav is null || !string.Equals(nav.Target.TypeName, target.Name, StringComparison.Ordinal))
                            continue;
                        if (!_subscriptions.Add((target.Name, stageName, subscriber.Name, nav.Name)))
                            continue;
                        var existingSubscriber = FindAncestor(targetCtx, subscriber.Name);
                        ScanContext subscriberCtx;
                        if (existingSubscriber is not null) {
                            subscriberCtx = existingSubscriber with { Entity = subscriber.Name };
                        }
                        else {
                            var backReference = BackReferenceName(target, subscriber, nav);
                            if (backReference is null || !TryAddNavigation(targetCtx, backReference, out var addedSubscriber)) {
                                ScanOneWaySubscriptionEffects(subscriber, target, subscription, targetCtx);
                                continue;
                            }
                            subscriberCtx = addedSubscriber with { Entity = subscriber.Name };
                        }
                        if (subscription.PeerBinding is { Length: > 0 } peerBinding) {
                            var previousPeer = _binders.TryGetValue(peerBinding, out var oldPeer) ? oldPeer : (ScanContext?)null;
                            _binders[peerBinding] = targetCtx with { Entity = target.Name };
                            AddBinding(peerBinding, target.Name, targetCtx.Path, _binders[peerBinding]);
                            try {
                                ScanEffects(subscriber, subscription.Effects, subscriberCtx);
                            }
                            finally {
                                if (previousPeer is { } p) _binders[peerBinding] = p;
                                else _binders.Remove(peerBinding);
                            }
                        }
                        else {
                            ScanEffects(subscriber, subscription.Effects, subscriberCtx);
                        }
                    }
                }
            }

            private static ScanContext? FindAncestor(ScanContext ctx, string entityName) {
                for (var current = ctx.Ancestor; current is not null; current = current.Ancestor) {
                    if (string.Equals(current.Entity, entityName, StringComparison.Ordinal))
                        return current;
                }
                return null;
            }

            private string? BackReferenceName(Entity target, Entity subscriber, Relationship subscriberNavigation) {
                if (subscriberNavigation.Inverse is { Length: > 0 } declared) {
                    var declaredPeer = target.Navigations.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, declared, StringComparison.Ordinal));
                    if (declaredPeer is not null)
                        return declaredPeer.Name;
                    return declared;
                }
                var peers = target.Navigations
                    .Where(candidate => !ReferenceEquals(candidate, subscriberNavigation)
                        && string.Equals(candidate.Target.TypeName, subscriber.Name, StringComparison.Ordinal))
                    .ToList();
                var declaring = peers.Where(candidate =>
                    string.Equals(candidate.Inverse, subscriberNavigation.Name, StringComparison.Ordinal)).ToList();
                if (declaring.Count > 0)
                    return declaring[0].Name;
                var unclaimed = peers.Where(candidate =>
                    string.IsNullOrEmpty(candidate.Inverse)
                    && !subscriber.Navigations.Any(other => !ReferenceEquals(other, subscriberNavigation)
                        && string.Equals(other.Target.TypeName, target.Name, StringComparison.Ordinal)
                        && string.Equals(other.Inverse, candidate.Name, StringComparison.Ordinal))).ToList();
                if (unclaimed.Count == 1)
                    return unclaimed[0].Name;
                return target.Navigations.FirstOrDefault(candidate =>
                    string.Equals(candidate.Target.TypeName, subscriber.Name, StringComparison.Ordinal))?.Name;
            }

            private void ScanOneWaySubscriptionEffects(
                Entity subscriber, Entity target, StageSubscription subscription, ScanContext targetCtx) {
                void Walk(IEnumerable<Effect> effects) {
                    foreach (var effect in effects) {
                        switch (effect) {
                            case InvokeActionEffect invoke
                                when invoke.TargetRelationship is not null
                                    && string.Equals(invoke.TargetRelationship, subscription.RelationshipName, StringComparison.Ordinal):
                                ScanInvokedAction(subscriber, target.Name, invoke.ActionName, targetCtx);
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
                Walk(subscription.Effects);
            }

            private void ScanSingleEffect(Entity entity, Effect effect, ScanContext ctx) =>
                ScanEffects(entity, [effect], ctx);

            private void ScanCreatedEntity(string typeName, ScanContext ctx) {
                if (!_entities.TryGetValue(typeName, out var created))
                    return;
                foreach (var policy in created.Policies)
                    ScanPolicy(created, policy, ctx with { Entity = created.Name });
            }

            private void ScanInvokedAction(Entity source, string targetEntityName, string actionName, ScanContext ctx) {
                if (!_entities.TryGetValue(targetEntityName, out var target))
                    return;
                var activeKey = (target.Name, actionName);
                if (!_activeActions.Add(activeKey))
                    return;
                try {
                    var key = (target.Name, actionName, ctx.Path, _ignoringGuardTerms, _ignoringEffectConditionTerms);
                    if (!_actions.Add(key))
                        return;
                    foreach (var action in _planner.ActionsNamed(target.Name, actionName)) {
                        foreach (var policy in action.Policies)
                            ScanPolicyExpression(target, policy, ctx);
                        ScanEffects(target, action.Effects, ctx);
                    }
                }
                finally {
                    _activeActions.Remove(activeKey);
                }
            }

            private bool IsCollectionNavigation(string entityName, string relationshipName) {
                if (!_entities.TryGetValue(entityName, out var entity))
                    return false;
                var nav = _planner.FindNavigation(entity, relationshipName);
                return nav is not null && Planner.IsCollection(nav);
            }

            private bool TryAddNavigation(ScanContext ctx, string relationshipName, out ScanContext child) {
                var pascal = DomainTypeMapping.ToPascalCase(relationshipName);
                bool isCollection = false;
                string? target = null;
                if (_entities.TryGetValue(ctx.Entity, out var entity)
                    && _planner.FindNavigation(entity, relationshipName) is { } nav) {
                    isCollection = Planner.IsCollection(nav);
                    target = nav.Target.TypeName;
                }
                if (target is null) {
                    child = ctx;
                    return false;
                }
                var branch = FindOrAdd(ctx, pascal, isCollection, target);
                var path = ctx.Path + "/" + pascal;
                child = new ScanContext(ctx.Root, branch, target, path) { Ancestor = ctx };
                return true;
            }

            private MutableBranch FindOrAdd(ScanContext ctx, string navigation, bool isCollection, string target) {
                var siblings = ctx.Parent?.Children ?? ctx.Root.Children;
                var branch = siblings.FirstOrDefault(candidate =>
                    string.Equals(candidate.Navigation, navigation, StringComparison.Ordinal));
                if (branch is null) {
                    branch = new MutableBranch(navigation, isCollection, target);
                    siblings.Add(branch);
                }
                branch.AddRequirement(new ActionReadRequirement(
                    new HashSet<DomainExpression>(_guardPath, ReferenceEqualityComparer.Instance),
                    new HashSet<DomainExpression>(_effectPath, ReferenceEqualityComparer.Instance),
                    new HashSet<DomainExpression>(_decidedPath, ReferenceEqualityComparer.Instance)));
                return branch;
            }

            private Entity EntityOf(string name) =>
                _entities.TryGetValue(name, out var entity) ? entity : _entity;

            private string ChildEntity(ScanContext ctx, string relationshipName) {
                var pascal = DomainTypeMapping.ToPascalCase(relationshipName);
                var branch = ctx.Parent?.Children.Concat(ctx.Root.Children).FirstOrDefault(candidate =>
                    string.Equals(candidate.Navigation, pascal, StringComparison.Ordinal));
                if (branch is not null && !ReferenceEquals(branch, ctx.Parent))
                    return branch.TargetEntity;
                if (_entities.TryGetValue(ctx.Entity, out var entity)
                    && _planner.FindNavigation(entity, relationshipName) is { } nav)
                    return nav.Target.TypeName;
                return ctx.Entity;
            }

            private void AddCrossDomain(ActionReadCrossDomainAccess access) {
                if (_crossDomain.Any(existing =>
                        existing.Kind == access.Kind
                        && ReferenceEquals(existing.Expression, access.Expression)
                        && ReferenceEquals(existing.Effect, access.Effect)))
                    return;
                _crossDomain.Add(access);
            }

            private sealed class MutableRoot(string name, string entity) {
                public string Name { get; } = name;
                public string Entity { get; } = entity;
                public List<MutableBranch> Children { get; } = [];
            }

            private sealed class MutableBranch(string navigation, bool isCollection, string targetEntity) {
                public string Navigation { get; } = navigation;
                public bool IsCollection { get; } = isCollection;
                public string TargetEntity { get; } = targetEntity;
                public List<MutableBranch> Children { get; } = [];
                public List<ActionReadRequirement> Requirements { get; } = [];

                public void AddRequirement(ActionReadRequirement requirement) {
                    foreach (var existing in Requirements) {
                        if (existing.GuardBarriers.SetEquals(requirement.GuardBarriers)
                            && existing.EffectConditionBarriers.SetEquals(requirement.EffectConditionBarriers)
                            && existing.DecidedBarriers.SetEquals(requirement.DecidedBarriers)) {
                            return;
                        }
                    }
                    Requirements.Add(requirement);
                }
            }

            private sealed record ScanContext(MutableRoot Root, MutableBranch? Parent, string Entity, string Path) {
                public ScanContext? Ancestor { get; init; }
            }
        }
    }
}
