using Poly.Extensions.Storage;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (ActionReads) — structural eager-load plan from StorageModel/AggregateModel.
// The host never walks the lowered module to guess what an action reads: a route loads every
// navigation the model names up to the deepest read its policies, effects and invoked actions can
// express.
public sealed partial class MinimalApiGenerator {
    /// <summary>
    /// The structural navigation tree an action route loads: <c>this</c> (the route entity), every
    /// navigation the model names up to <see cref="MaxNavigationDepth"/>, and the same tree for
    /// every entity-typed parameter. What an action reads is meaning owned by the module, not a
    /// second Product walk.
    /// </summary>
    internal ActionReads ReadsOf(Entity entity, BehaviorAction action) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        var roots = new List<ReadRoot> {
            new("this", entity.Name, StructuralChildren(entity.Name, MaxNavigationDepth(), referencedOnly: true)),
        };
        foreach (var parameter in action.Parameters) {
            if (!parameter.IsEntityRef)
                continue;
            roots.Add(new ReadRoot(parameter.Name, parameter.TypeName,
                StructuralChildren(parameter.TypeName, MaxNavigationDepth(), referencedOnly: true)));
        }
        return new ActionReads(entity.Name, action.Name, roots);
    }

    /// <summary><see cref="ReadsOf(Entity, BehaviorAction)"/> by name.</summary>
    internal ActionReads ReadsOf(string entityName, string actionName) {
        var entity = _entities.Single(e => e.Name == entityName);
        return ReadsOf(entity, GetBehaviorActions(entity).First(a => a.Name == actionName));
    }

    /// <summary>
    /// The structural tree a create route loads for each Required link target: one root per
    /// Required link slot (named by its camel-case parameter), holding the target's structural
    /// navigation tree; <c>this</c> has no children because Create reads no stored navigation of it.
    /// </summary>
    internal ActionReads ReadsOfCreate(Entity entity, IReadOnlySet<string>? linksOverride = null) {
        ArgumentNullException.ThrowIfNull(entity);
        var slots = GetCreateSlots(entity).Where(IsRequiredLink).ToList();
        var links = linksOverride
            ?? slots.Select(s => ToCamelCase(s.Name)).ToHashSet(StringComparer.Ordinal);
        var byParameter = slots.ToDictionary(s => ToCamelCase(s.Name), StringComparer.Ordinal);
        foreach (var link in links) {
            if (!byParameter.ContainsKey(link))
                throw new ActionReadsRefusedException(
                    $"Action '{entity.Name}.Create' cannot be served over HTTP: link parameter '{link}' matches no required link slot.");
        }
        var roots = new List<ReadRoot> { new("this", entity.Name, []) };
        var createDepth = Math.Max(2, MaxNavigationDepth());
        foreach (var (parameter, slot) in byParameter) {
            if (!links.Contains(parameter))
                continue;
            roots.Add(new ReadRoot(parameter, slot.Type.TypeName,
                StructuralChildren(slot.Type.TypeName, createDepth, referencedOnly: false)));
        }
        return new ActionReads(entity.Name, "Create", roots);
    }

    private int? _maxNavigationDepth;
    private int? _maxNavigationChainDepth;
    private IReadOnlySet<string>? _referencedNames;
    private readonly Dictionary<(string Entity, string Action), int> _actionDepthCache = [];
    private readonly HashSet<string> _depthVisiting = [];

    private IReadOnlySet<string> ReferencedNavigationNames() {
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
                case CreateEntityInRelationshipEffect createInRelationship:
                    Add(createInRelationship.RelationshipName);
                    break;
            }
            foreach (var child in node.Children)
                Walk(child);
        }
        Walk(_domain);
        _referencedNames = names;
        return names;
    }

    private IReadOnlyList<ReadNode> StructuralChildren(string entityName, int maxDepth, bool referencedOnly) {
        if (!_storageLookup.ContainsKey(entityName) || maxDepth <= 0)
            return [];
        return StructuralChildrenAt(entityName, maxDepth, referencedOnly, depth: 0);
    }

    /// <summary>
    /// Every navigation path up to the deepest read the domain's policies, effects and invoked
    /// actions can express. Action routes load only navigations the model actually names; a create
    /// target also loads its structural links to the same depth.
    /// </summary>
    private List<ReadNode> StructuralChildrenAt(
        string entityName,
        int maxDepth,
        bool referencedOnly,
        int depth) {
        if (!_storageLookup.TryGetValue(entityName, out var store) || depth >= maxDepth)
            return [];
        var nodes = new List<ReadNode>();
        foreach (var navigation in store.CollectionNavigations.Concat(store.ReferenceNavigations)) {
            var target = navigation.TargetEntityName;
            if (!_storageLookup.ContainsKey(target))
                continue;
            if (referencedOnly && !ReferencedNavigationNames().Contains(navigation.PropertyName))
                continue;
            var children = StructuralChildrenAt(target, maxDepth, referencedOnly, depth + 1);
            nodes.Add(new ReadNode(
                navigation.PropertyName,
                navigation.IsCollection,
                target,
                children,
                navigation.IsCollection && children.Count > 0));
        }
        return nodes;
    }

    /// <summary>
    /// The deepest navigation path a route can read: expression navigation chains, effect
    /// relationship hops, and invoked actions across the whole call chain. A path beyond this
    /// bound cannot be reached by the model's own policies or actions.
    /// </summary>
    private int MaxNavigationDepth() {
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
            if (FindEntity(entityName) is { } entity) {
                foreach (var action in entity.Actions.Where(a => string.Equals(a.Name, actionName, StringComparison.Ordinal))
                    .Concat(entity.Stages.SelectMany(s => s.Actions).Where(a => string.Equals(a.Name, actionName, StringComparison.Ordinal))))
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
        Math.Max(MaxNavigationChainDepth(),
            1 + EffectListDepth(entityName, subscription.Effects));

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

    private Entity? FindEntity(string entityName) =>
        _entities.FirstOrDefault(e => string.Equals(e.Name, entityName, StringComparison.Ordinal));

    private string? RelationshipTarget(string entityName, string relationshipName) {
        if (_analysis.TryGetRelationship(_domain, entityName, relationshipName, out var relationship)
            && relationship is not null)
            return relationship.Target.TypeName;
        if (_analysis.TryGetRelationship(entityName, relationshipName, out relationship)
            && relationship is not null)
            return relationship.Target.TypeName;
        var pascal = DomainTypeMapping.ToPascalCase(relationshipName);
        var fallback = FindEntity(entityName)?.Navigations.FirstOrDefault(n =>
            string.Equals(n.Name, relationshipName, StringComparison.Ordinal)
            || string.Equals(DomainTypeMapping.ToPascalCase(n.Name), pascal, StringComparison.Ordinal));
        return fallback?.Target.TypeName;
    }

    /// <summary>The deepest navigation chain (relationship/owned/quantifier count) any expression in
    /// the domain spells.</summary>
    private int MaxNavigationChainDepth() {
        _maxNavigationChainDepth ??= ComputeMaxNavigationChainDepth(_domain);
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
}

/// <summary>One action's structural load tree. A root is <c>this</c> or an entity-typed parameter.</summary>
internal sealed record ActionReads(string Entity, string Action, IReadOnlyList<ReadRoot> Roots) {
    internal static bool SubscribersEmptyOverHttp => true;

    public string Render() => string.Join("; ", Roots.Select(r => r.Render()));
}

/// <summary>A root of the tree and the navigations loaded from it.</summary>
internal sealed record ReadRoot(string Name, string Entity, IReadOnlyList<ReadNode> Children) {
    public string Render() => $"{Name}{{{ReadNode.RenderAll(Children)}}}";
}

/// <summary>One navigation load. A collection node's children apply to every item; <c>ItemsDescended</c>
/// says the items are iterated (it has deeper loads) rather than only loaded.</summary>
internal sealed record ReadNode(
    string Navigation,
    bool IsCollection,
    string TargetEntity,
    IReadOnlyList<ReadNode> Children,
    bool ItemsDescended) {
    public string Render() {
        var name = IsCollection ? $"{Navigation}[{(ItemsDescended ? "items" : "loaded")}]" : Navigation;
        return Children.Count == 0 ? name : $"{name}{{{RenderAll(Children)}}}";
    }

    internal static string RenderAll(IReadOnlyList<ReadNode> nodes) => string.Join(", ", nodes.Select(n => n.Render()));
}

/// <summary>A host-generation refusal naming an action/create whose structural links cannot be served.</summary>
internal sealed class ActionReadsRefusedException(string message) : InvalidOperationException(message);

/// <summary>C#'s scalar/top definition classification shared by Product's host shaping.</summary>
internal static class ProductTypeShape {
    internal static bool IsTopDefinition(ITypeSystem system, ITypeDefinition definition) =>
        system.Bind("object") is { } top && system.IsSame(top, definition);

    internal static bool IsScalarDefinition(ITypeSystem system, ITypeDefinition definition) =>
        system.Rule<Poly.Interpretation.Analysis.Semantics.ITypeShapeRules>() is { } shape
        && (shape.ShapeOf(definition) is not null
            || (system.Bind("string") is { } text && system.IsSame(text, definition))
            || ClrBuiltInRules.IsCalendarType(definition) || ClrBuiltInRules.IsGuid(definition)
            || ClrBuiltInRules.IsByteArray(definition));
}
