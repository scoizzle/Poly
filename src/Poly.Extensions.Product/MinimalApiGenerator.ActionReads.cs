using Poly.Extensions.Storage;
using Poly.DomainModeling.Analysis;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (ActionReads) — structural eager-load plan from StorageModel/AggregateModel.
// The host never walks the lowered module to guess what an action reads: a route loads the
// owned aggregate subtree plus one hop of links.
public sealed partial class MinimalApiGenerator {
    /// <summary>
    /// The structural navigation tree an action route loads: <c>this</c> (the route entity), its
    /// owned aggregate subtree plus one hop of links, and the same tree for every entity-typed
    /// parameter. What an action reads is meaning owned by the module, not a second Product walk.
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

    private IReadOnlyList<ReadNode> StructuralChildren(string entityName) {
        if (!_storageLookup.ContainsKey(entityName))
            return [];
        var path = new HashSet<string>(StringComparer.Ordinal) { entityName };
        return StructuralChildren(entityName, path, allowLinks: true);
    }

    /// <summary>The owned aggregate subtree is expanded at any depth; a non-owned link loads its target
    /// and that target's owned subtree, but does not walk a second link.</summary>
    private List<ReadNode> StructuralChildren(string entityName, HashSet<string> path, bool allowLinks) {
        if (!_storageLookup.TryGetValue(entityName, out var store))
            return [];
        var nodes = new List<ReadNode>();
        foreach (var navigation in store.CollectionNavigations.Concat(store.ReferenceNavigations)) {
            var target = navigation.TargetEntityName;
            if (!_storageLookup.ContainsKey(target) || path.Contains(target))
                continue;
            var owned = IsOwnedNavigation(entityName, navigation);
            if (!owned && !allowLinks)
                continue;
            path.Add(target);
            var children = StructuralChildren(target, path, owned && allowLinks);
            path.Remove(target);
            nodes.Add(new ReadNode(
                navigation.PropertyName,
                navigation.IsCollection,
                target,
                children,
                navigation.IsCollection && children.Count > 0));
        }
        return nodes;
    }

    private bool IsOwnedNavigation(string ownerEntity, StorageNavigation navigation) =>
        navigation.SourceOwnsTarget
        || (_aggregateLookup.TryGetValue(navigation.TargetEntityName, out var target)
            && string.Equals(target.AggregateParentName, ownerEntity, StringComparison.Ordinal));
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
