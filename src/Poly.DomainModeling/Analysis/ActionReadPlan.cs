using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>The site an <see cref="ActionReadPlan"/> was computed for.</summary>
public enum ActionReadPlanKind {
    /// <summary>An action's route load (this, entity-typed parameters and invoked actions).</summary>
    Action,
    /// <summary>A policy query's read tree.</summary>
    Policy,
    /// <summary>A create route's required-link load tree.</summary>
    Create,
    /// <summary>A watcher-side subscription read tree.</summary>
    Subscription,
    /// <summary>A subscription plan entry's receiver read tree.</summary>
    SubscriptionEntry,
}

/// <summary>
/// The expression nodes whose ignore/decide status can drop one read occurrence. A node survives
/// filtering when at least one occurrence reads it and no barrier on that occurrence is ignored.
/// </summary>
public sealed record ActionReadRequirement(
    IReadOnlySet<DomainExpression> GuardBarriers,
    IReadOnlySet<DomainExpression> EffectConditionBarriers,
    IReadOnlySet<DomainExpression> DecidedBarriers) {
    /// <summary>True when this occurrence survives the given ignored/decided expression sets.</summary>
    public bool Survives(
        IReadOnlySet<DomainExpression>? ignoredGuardNodes,
        IReadOnlySet<DomainExpression>? ignoredEffectConditionNodes,
        IReadOnlySet<DomainExpression>? decidedNodes) {
        if (Overlaps(DecidedBarriers, decidedNodes))
            return false;
        if (Overlaps(GuardBarriers, ignoredGuardNodes))
            return false;
        if (Overlaps(EffectConditionBarriers, ignoredEffectConditionNodes))
            return false;
        return true;

        static bool Overlaps(IReadOnlySet<DomainExpression> barriers, IReadOnlySet<DomainExpression>? ignored) {
            if (ignored is not { Count: > 0 } || barriers.Count == 0)
                return false;
            foreach (var node in barriers)
                if (ignored.Contains(node))
                    return true;
            return false;
        }
    }
}

/// <summary>One navigation load in a neutral action read tree. It carries no EF include syntax or filter.</summary>
public sealed record ActionReadNode(
    string Navigation,
    bool IsCollection,
    string TargetEntity,
    IReadOnlyList<ActionReadNode> Children,
    bool ItemsDescended,
    IReadOnlyList<ActionReadRequirement> Requirements) {
    /// <summary>True when the collection's items are descended into (it has deeper loads).</summary>
    public bool IsIterated => IsCollection && Children.Count > 0;

    public string Render() {
        var name = IsCollection ? $"{Navigation}[{(ItemsDescended ? "items" : "loaded")}]" : Navigation;
        return Children.Count == 0 ? name : $"{name}{{{ActionReadPlan.RenderNodes(Children)}}}";
    }
}

/// <summary>A root of the read tree: <c>this</c>, an entity-typed parameter, or a create link parameter.</summary>
public sealed record ActionReadRoot(
    string Name,
    string Entity,
    IReadOnlyList<ActionReadNode> Children) {
    public string Render() => $"{Name}{{{ActionReadPlan.RenderNodes(Children)}}}";
}

/// <summary>One binder introduced while scanning (loop item, subscription peer binding) and its entity.</summary>
public sealed record ActionReadBinding(string Name, string Entity, string Path);

/// <summary>What kind of cross-domain read a neutral read plan records.</summary>
public enum ActionReadCrossDomainKind {
    MemberRead,
    Invoke,
}

/// <summary>A cross-domain read occurrence encountered while scanning an action, policy or subscription.</summary>
public sealed record ActionReadCrossDomainAccess(
    ActionReadCrossDomainKind Kind,
    string TargetEntity,
    CrossDomainAccessTarget Target,
    string? PolicyName = null,
    string? ActionName = null,
    DomainExpression? Expression = null,
    Effect? Effect = null);

/// <summary>
/// Storage-neutral read plan for one action/policy/subscription/create site. It names only the
/// structural navigation graph (roots, collection iteration, cross-domain facts, bindings and
/// invoked-action reads); storage decides filters, projections and query shape.
/// </summary>
public sealed record ActionReadPlan(
    ActionReadPlanKind Kind,
    string Entity,
    string Name,
    IReadOnlyList<ActionReadRoot> Roots,
    IReadOnlyList<ActionReadCrossDomainAccess> CrossDomainReads,
    IReadOnlyList<ActionReadBinding> Bindings) {
    /// <summary>For subscription plans: whether the watcher relationship itself is loaded.</summary>
    public bool IncludeRelationship { get; init; } = true;

    /// <summary>The stage a stage-scoped action definition belongs to, when known.</summary>
    public string? StageName { get; init; }

    /// <summary>The policy a policy plan was built for, when known.</summary>
    public Policy? Policy { get; init; }

    /// <summary>The subscription entry a subscription-entry plan was built for, when known.</summary>
    public SubscriptionPlanEntry? SubscriptionEntry { get; init; }

    /// <summary>Rendered form of the tree, matching the historical read-plan rendering.</summary>
    public string Render() => string.Join("; ", Roots.Select(root => root.Render()));

    internal static string RenderNodes(IReadOnlyList<ActionReadNode> nodes) =>
        string.Join(", ", nodes.Select(node => node.Render()));

    /// <summary>
    /// Filters the plan by ignored guard terms, ignored effect-condition terms and decided fact
    /// nodes, without re-walking the domain. Occurrences dropped by the changed sets disappear;
    /// roots stay so parameter roots remain explicit.
    /// </summary>
    public ActionReadPlan Filter(
        IReadOnlySet<DomainExpression>? ignoredGuardNodes = null,
        IReadOnlySet<DomainExpression>? ignoredEffectConditionNodes = null,
        IReadOnlySet<DomainExpression>? decidedNodes = null) {
        var hasGuard = ignoredGuardNodes is { Count: > 0 };
        var hasEffect = ignoredEffectConditionNodes is { Count: > 0 };
        var hasDecided = decidedNodes is { Count: > 0 };
        if (!hasGuard && !hasEffect && !hasDecided)
            return this;
        var roots = Roots
            .Select(root => root with { Children = FilterNodes(root.Children) })
            .ToList();
        return this with { Roots = roots };

        IReadOnlyList<ActionReadNode> FilterNodes(IReadOnlyList<ActionReadNode> nodes) {
            var kept = new List<ActionReadNode>();
            foreach (var node in nodes) {
                if (node.Requirements.Count > 0
                    && !node.Requirements.Any(requirement => requirement.Survives(
                        ignoredGuardNodes, ignoredEffectConditionNodes, decidedNodes))) {
                    continue;
                }
                var children = FilterNodes(node.Children);
                kept.Add(node with { Children = children, ItemsDescended = node.IsCollection && children.Count > 0 });
            }
            return kept;
        }
    }

    /// <summary>Merges roots of several plans for the same root entity into one tree (union by navigation).</summary>
    public static ActionReadPlan Merge(
        ActionReadPlanKind kind,
        string entity,
        string name,
        IEnumerable<ActionReadPlan> plans,
        bool? includeRelationship = null) {
        var planList = plans.ToList();
        var rootOrder = new List<string>();
        var roots = new Dictionary<string, (string Entity, List<ActionReadNode> Children)>(StringComparer.Ordinal);
        void MergeNodes(List<ActionReadNode> target, IReadOnlyList<ActionReadNode> source) {
            foreach (var node in source) {
                var existingIndex = target.FindIndex(candidate =>
                    string.Equals(candidate.Navigation, node.Navigation, StringComparison.Ordinal));
                if (existingIndex < 0) {
                    target.Add(node);
                    continue;
                }
                var existing = target[existingIndex];
                var children = existing.Children.ToList();
                MergeNodes(children, node.Children);
                var requirements = existing.Requirements
                    .Concat(node.Requirements)
                    .Where((requirement, index) => existing.Requirements
                        .Concat(node.Requirements)
                        .Take(index)
                        .All(previous => !SameRequirement(previous, requirement)))
                    .ToList();
                target[existingIndex] = existing with {
                    Children = children,
                    ItemsDescended = existing.IsCollection && children.Count > 0,
                    Requirements = requirements,
                };
            }
        }
        foreach (var plan in planList) {
            foreach (var root in plan.Roots) {
                if (!roots.TryGetValue(root.Name, out var existing)) {
                    rootOrder.Add(root.Name);
                    roots[root.Name] = (root.Entity, [.. root.Children]);
                    continue;
                }
                MergeNodes(existing.Children, root.Children);
            }
        }
        var mergedRoots = rootOrder
            .Select(rootName => new ActionReadRoot(rootName, roots[rootName].Entity, roots[rootName].Children))
            .ToList();
        var crossDomain = planList.SelectMany(plan => plan.CrossDomainReads)
            .Distinct(CrossDomainReadIdentityComparer.Instance)
            .ToList();
        var bindings = planList.SelectMany(plan => plan.Bindings)
            .DistinctBy(binding => (binding.Name, binding.Entity, binding.Path))
            .ToList();
        return new ActionReadPlan(kind, entity, name, mergedRoots, crossDomain, bindings) {
            IncludeRelationship = includeRelationship ?? planList.FirstOrDefault()?.IncludeRelationship ?? true,
        };
    }

    private static bool SameRequirement(ActionReadRequirement left, ActionReadRequirement right) =>
        left.GuardBarriers.SetEquals(right.GuardBarriers)
        && left.EffectConditionBarriers.SetEquals(right.EffectConditionBarriers)
        && left.DecidedBarriers.SetEquals(right.DecidedBarriers);

    private sealed class CrossDomainReadIdentityComparer : IEqualityComparer<ActionReadCrossDomainAccess> {
        public static CrossDomainReadIdentityComparer Instance { get; } = new();

        public bool Equals(ActionReadCrossDomainAccess? left, ActionReadCrossDomainAccess? right) {
            if (ReferenceEquals(left, right))
                return true;
            if (left is null || right is null)
                return false;
            return left.Kind == right.Kind
                && ReferenceEquals(left.Expression, right.Expression)
                && ReferenceEquals(left.Effect, right.Effect);
        }

        public int GetHashCode(ActionReadCrossDomainAccess access) =>
            HashCode.Combine(access.Kind, System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(access.Expression),
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(access.Effect));
    }
}

/// <summary>Per-domain published read plans (<see cref="ActionReadPlanPass"/>).</summary>
public sealed record ActionReadPlanMetadata(
    IReadOnlyList<ActionReadPlan> ActionPlans,
    IReadOnlyList<ActionReadPlan> PolicyPlans,
    IReadOnlyList<ActionReadPlan> CreatePlans,
    IReadOnlyList<ActionReadPlan> SubscriptionPlans,
    IReadOnlyList<ActionReadPlan> SubscriptionEntryPlans) : IAnalysisMetadata {
    /// <summary>The combined read plan for an entity's action name (entity-level and stage copies).</summary>
    public ActionReadPlan? FindActionPlan(Entity entity, Action action) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        return FindActionPlan(entity.Name, action.Name);
    }

    public ActionReadPlan? FindActionPlan(Entity entity, string actionName) {
        ArgumentNullException.ThrowIfNull(entity);
        return FindActionPlan(entity.Name, actionName);
    }

    public ActionReadPlan? FindActionPlan(string entityName, string actionName) =>
        ActionPlans.FirstOrDefault(plan =>
            string.Equals(plan.Entity, entityName, StringComparison.Ordinal)
            && string.Equals(plan.Name, actionName, StringComparison.Ordinal));

    public ActionReadPlan? FindPolicyPlan(Entity entity, string policyName) {
        ArgumentNullException.ThrowIfNull(entity);
        return FindPolicyPlan(entity.Name, policyName);
    }

    public ActionReadPlan? FindPolicyPlan(string entityName, string policyName) =>
        PolicyPlans.FirstOrDefault(plan =>
            string.Equals(plan.Entity, entityName, StringComparison.Ordinal)
            && string.Equals(plan.Name, policyName, StringComparison.Ordinal));

    public ActionReadPlan? FindCreatePlan(Entity entity) {
        ArgumentNullException.ThrowIfNull(entity);
        return FindCreatePlan(entity.Name);
    }

    public ActionReadPlan? FindCreatePlan(string entityName) =>
        CreatePlans.FirstOrDefault(plan => string.Equals(plan.Entity, entityName, StringComparison.Ordinal));

    public ActionReadPlan? FindSubscriptionPlan(Entity watcher, string relationshipName, bool includeRelationship = true) {
        ArgumentNullException.ThrowIfNull(watcher);
        return SubscriptionPlans.FirstOrDefault(plan =>
            string.Equals(plan.Entity, watcher.Name, StringComparison.Ordinal)
            && string.Equals(plan.Name, relationshipName, StringComparison.Ordinal)
            && plan.IncludeRelationship == includeRelationship);
    }

    public ActionReadPlan? FindSubscriptionEntryPlan(SubscriptionPlanEntry entry) {
        ArgumentNullException.ThrowIfNull(entry);
        return SubscriptionEntryPlans.FirstOrDefault(plan =>
            ReferenceEquals(plan.SubscriptionEntry, entry)
            || plan.SubscriptionEntry is { } candidate
                && string.Equals(candidate.SubscriptionId, entry.SubscriptionId, StringComparison.Ordinal)
                && string.Equals(candidate.ConsumerEntityName, entry.ConsumerEntityName, StringComparison.Ordinal));
    }
}

/// <summary>Fail-closed accessors for <see cref="ActionReadPlanMetadata"/>.</summary>
public static class ActionReadPlanExtensions {
    public static ActionReadPlanMetadata? GetActionReadPlan(this INodeMetadataProvider provider, Domain domain) {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(domain);
        return provider.GetMetadata<ActionReadPlanMetadata>(domain);
    }

    public static ActionReadPlanMetadata RequireActionReadPlan(this INodeMetadataProvider provider, Domain domain) {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(domain);
        return provider.RequireMetadata<ActionReadPlanMetadata>(domain);
    }

    public static ActionReadPlan? GetPolicyReadPlan(this INodeMetadataProvider provider, Domain domain, Entity entity, string policyName) =>
        provider.GetActionReadPlan(domain)?.FindPolicyPlan(entity, policyName);
}