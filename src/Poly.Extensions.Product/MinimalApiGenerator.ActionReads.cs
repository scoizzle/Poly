using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Storage;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (ActionReads) — compatibility view over the analysis-published
// ActionReadPlanMetadata / QueryLoadPlanMetadata. Product no longer walks the domain to plan reads.
public sealed partial class MinimalApiGenerator {
    private ActionReadPlanMetadata ActionReadPlans =>
        _analysis.GetActionReadPlan(_domain)
        ?? (_analysis.GetTypeLookup()?.Domain is { } source && !ReferenceEquals(source, _domain)
            ? _analysis.GetActionReadPlan(source)
            : null)
        ?? throw new InvalidOperationException(
            $"Domain analysis for '{_domain.Name}' did not produce {nameof(ActionReadPlanMetadata)}.");

    private QueryLoadPlan QueryLoadPlans =>
        _analysis.GetQueryLoadPlan(_domain)
        ?? (_analysis.GetTypeLookup()?.Domain is { } source && !ReferenceEquals(source, _domain)
            ? _analysis.GetQueryLoadPlan(source)
            : null)
        ?? throw new InvalidOperationException(
            $"Domain analysis for '{_domain.Name}' did not produce {nameof(QueryLoadPlanMetadata)}.");

    internal ActionReads ReadsOf(Entity entity, BehaviorAction action) =>
        ReadsOf(entity, action, ignoredGuardNodes: null);

    internal ActionReads ReadsOf(Entity entity, BehaviorAction action, IReadOnlySet<DomainExpression>? ignoredGuardNodes,
        IReadOnlySet<DomainExpression>? ignoredEffectConditionNodes = null, IReadOnlySet<DomainExpression>? decidedNodes = null) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        var plan = ActionReadPlans.FindActionPlan(entity.Name, action.Name)
            ?? throw new InvalidOperationException(
                $"ActionReadPlanMetadata has no read plan for action '{entity.Name}.{action.Name}'.");
        return ActionReads.FromPlan(plan.Filter(ignoredGuardNodes, ignoredEffectConditionNodes, decidedNodes));
    }

    internal ActionReads ReadsOfPolicy(Entity entity, string policyName) {
        ArgumentNullException.ThrowIfNull(entity);
        var plan = ActionReadPlans.FindPolicyPlan(entity, policyName)
            ?? throw new InvalidOperationException(
                $"ActionReadPlanMetadata has no read plan for policy '{entity.Name}.{policyName}'.");
        return ActionReads.FromPlan(plan);
    }

    internal ActionReads ReadsOf(string entityName, string actionName) {
        var plan = ActionReadPlans.FindActionPlan(entityName, actionName)
            ?? throw new InvalidOperationException(
                $"ActionReadPlanMetadata has no read plan for action '{entityName}.{actionName}'.");
        return ActionReads.FromPlan(plan);
    }

    internal ActionReads ReadsOfCreate(Entity entity, IReadOnlySet<string>? linksOverride = null) {
        ArgumentNullException.ThrowIfNull(entity);
        var plan = ActionReadPlans.FindCreatePlan(entity)
            ?? throw new InvalidOperationException(
                $"ActionReadPlanMetadata has no create read plan for entity '{entity.Name}'.");
        if (linksOverride is null)
            return ActionReads.FromPlan(plan);
        var known = plan.Roots
            .Where(root => !string.Equals(root.Name, "this", StringComparison.Ordinal))
            .Select(root => root.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var link in linksOverride) {
            if (!known.Contains(link))
                throw new ActionReadsRefusedException(
                    $"Action '{entity.Name}.Create' cannot be served over HTTP: link parameter '{link}' matches no required link slot.");
        }
        var roots = plan.Roots.Where(root =>
            string.Equals(root.Name, "this", StringComparison.Ordinal) || linksOverride.Contains(root.Name));
        return ActionReads.FromPlan(plan with { Roots = [.. roots] });
    }

    internal ActionReads ReadsOfSubscriptionEntry(Entity consumer, SubscriptionPlanEntry entry) {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(entry);
        var plan = ActionReadPlans.FindSubscriptionEntryPlan(entry)
            ?? throw new InvalidOperationException(
                $"ActionReadPlanMetadata has no subscription entry read plan for '{entry.SubscriptionId}'.");
        return ActionReads.FromPlan(plan);
    }

    internal ActionReads ReadsOfSubscriptions(Entity watcher, IEnumerable<StageSubscription> subscriptions, bool includeRelationship = true) {
        ArgumentNullException.ThrowIfNull(watcher);
        ArgumentNullException.ThrowIfNull(subscriptions);
        var relationships = subscriptions
            .Select(subscription => subscription.RelationshipName)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var plans = new List<ActionReadPlan>();
        foreach (var relationship in relationships) {
            var plan = ActionReadPlans.FindSubscriptionPlan(watcher, relationship, includeRelationship)
                ?? throw new InvalidOperationException(
                    $"ActionReadPlanMetadata has no subscription read plan for '{watcher.Name}.{relationship}'.");
            plans.Add(plan);
        }
        if (plans.Count == 0)
            return new ActionReads(watcher.Name, "subscriptions", []);
        var merged = ActionReadPlan.Merge(
            ActionReadPlanKind.Subscription, watcher.Name, "subscriptions", plans, includeRelationship);
        return ActionReads.FromPlan(merged);
    }

    private Entity? FindEntity(string entityName) =>
        _entities.FirstOrDefault(entity => string.Equals(entity.Name, entityName, StringComparison.Ordinal));

    private string? RelationshipTarget(string entityName, string relationshipName) {
        if (_analysis.TryGetRelationship(_domain, entityName, relationshipName, out var relationship)
            && relationship is not null)
            return relationship.Target.TypeName;
        if (_analysis.TryGetRelationship(entityName, relationshipName, out relationship)
            && relationship is not null)
            return relationship.Target.TypeName;
        var pascal = DomainTypeMapping.ToPascalCase(relationshipName);
        var fallback = FindEntity(entityName)?.Navigations.FirstOrDefault(navigation =>
            string.Equals(navigation.Name, relationshipName, StringComparison.Ordinal)
            || string.Equals(DomainTypeMapping.ToPascalCase(navigation.Name), pascal, StringComparison.Ordinal));
        return fallback?.Target.TypeName;
    }
}

/// <summary>One action's structural load tree. A root is <c>this</c> or an entity-typed parameter.</summary>
internal sealed record ActionReads(string Entity, string Action, IReadOnlyList<ReadRoot> Roots) {
    public string Render() => string.Join("; ", Roots.Select(r => r.Render()));

    public static ActionReads FromPlan(ActionReadPlan plan) => new(
        plan.Entity,
        plan.Name,
        [.. plan.Roots.Select(root => new ReadRoot(
            root.Name,
            root.Entity,
            [.. root.Children.Select(ReadNode.FromNode)]))]);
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

    internal static ReadNode FromNode(ActionReadNode node) => new(
        node.Navigation,
        node.IsCollection,
        node.TargetEntity,
        [.. node.Children.Select(FromNode)],
        node.ItemsDescended);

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
