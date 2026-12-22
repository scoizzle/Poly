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
// reachable navigation path, guarded against entity-type cycles.
public sealed partial class MinimalApiGenerator {
    /// <summary>
    /// The structural navigation tree an action route loads: <c>this</c> (the route entity), every
    /// reachable navigation path guarded against an entity-type cycle, and the same tree for every
    /// entity-typed parameter. What an action reads is meaning owned by the module, not a second
    /// Product walk.
    /// </summary>
    internal ActionReads ReadsOf(Entity entity, BehaviorAction action) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        var roots = new List<ReadRoot> {
            new("this", entity.Name, StructuralChildren(entity.Name)),
        };
        foreach (var parameter in action.Parameters) {
            if (!parameter.IsEntityRef)
                continue;
            roots.Add(new ReadRoot(parameter.Name, parameter.TypeName, StructuralChildren(parameter.TypeName)));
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
        foreach (var (parameter, slot) in byParameter) {
            if (!links.Contains(parameter))
                continue;
            roots.Add(new ReadRoot(parameter, slot.Type.TypeName, StructuralChildren(slot.Type.TypeName)));
        }
        return new ActionReads(entity.Name, "Create", roots);
    }

    private int? _maxNavigationChainDepth;
    private IReadOnlySet<string>? _referencedNames;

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

    private IReadOnlyList<ReadNode> StructuralChildren(string entityName) {
        if (!_storageLookup.ContainsKey(entityName))
            return [];
        var path = new HashSet<string>(StringComparer.Ordinal) { entityName };
        return StructuralChildren(entityName, path, MaxNavigationChainDepth(), selfLinks: 0);
    }

    /// <summary>
    /// Every navigation path is expanded transitively with an entity-type cycle guard. A self-link
    /// chain expands to the deepest navigation chain the domain's policies/actions can express
    /// (a structural read cannot ask the module for an unbounded path); a non-self link whose target
    /// is already on the path is loaded as a leaf row, so A → B → A to another row is fetched.
    /// </summary>
    private List<ReadNode> StructuralChildren(
        string entityName,
        HashSet<string> path,
        int maxSelfLinks,
        int selfLinks) {
        if (!_storageLookup.TryGetValue(entityName, out var store))
            return [];
        var nodes = new List<ReadNode>();
        foreach (var navigation in store.CollectionNavigations.Concat(store.ReferenceNavigations)) {
            var target = navigation.TargetEntityName;
            if (!_storageLookup.ContainsKey(target))
                continue;
            List<ReadNode> children;
            if (string.Equals(target, entityName, StringComparison.Ordinal)) {
                if (!ReferencedNavigationNames().Contains(navigation.PropertyName))
                    continue;
                children = selfLinks >= maxSelfLinks
                    ? []
                    : StructuralChildren(target, path, maxSelfLinks, selfLinks + 1);
            }
            else if (path.Contains(target)) {
                children = [];
            }
            else {
                path.Add(target);
                children = StructuralChildren(target, path, maxSelfLinks, 0);
                path.Remove(target);
            }
            nodes.Add(new ReadNode(
                navigation.PropertyName,
                navigation.IsCollection,
                target,
                children,
                navigation.IsCollection && children.Count > 0));
        }
        return nodes;
    }

    /// <summary>The deepest navigation chain (relationship/owned/quantifier count) any expression in
    /// the domain spells; a self-link repeat beyond it cannot be named by the model's own policies
    /// or action bodies.</summary>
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
        static int ChildrenDepth(Node node) {
            var depth = 0;
            foreach (var child in node.Children) {
                if (child is DomainExpression nested)
                    depth = Math.Max(depth, NavigationChainDepth(nested));
                else
                    depth = Math.Max(depth, ChildrenDepth(child));
            }
            return depth;
        }

        return expression switch {
            RelationshipNavigation navigation => 1 + ChildrenDepth(navigation.TargetProperty),
            OwnedAccess owned => 1 + ChildrenDepth(owned.Inner),
            AnyExpr any => 1 + ChildrenDepth(any.Body),
            AllExpr all => 1 + ChildrenDepth(all.Body),
            NoneExpr none => 1 + ChildrenDepth(none.Body),
            CountExpr count => 1 + (count.Body is null ? 0 : ChildrenDepth(count.Body)),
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
