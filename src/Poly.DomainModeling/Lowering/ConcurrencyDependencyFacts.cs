using System.Runtime.CompilerServices;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// #1597 write-skew dependencies known statically from the domain model:
/// <list type="bullet">
/// <item>every owned collection an entity reads in a guard/policy/condition, so an action that appends
/// to or removes from it registers <c>RequireVersion(owner)</c> and serialises against the reader;</item>
/// <item>every child property a collection quantifier reads, so a child mutation that changes that
/// property registers <c>RequireVersion(owner)</c> through the child's owner navigation;</item>
/// <item>every other entity singular navigation read in a guard/policy, so the guard registers
/// <c>RequireVersion(other)</c>.</item>
/// </list>
/// </summary>
internal sealed class ConcurrencyDependencyFacts {
    private static readonly ConditionalWeakTable<Domain, ConcurrencyDependencyFacts> Cache = new();

    private readonly IReadOnlyDictionary<string, IReadOnlySet<string>> _guardedCollections;
    private readonly IReadOnlyDictionary<(string Child, string Property), IReadOnlyList<OwnerDependency>> _watchedChildProperties;
    private readonly IReadOnlyDictionary<string, IReadOnlySet<string>> _mutableProperties;
    private Domain? _domain;

    internal sealed record OwnerDependency(string OwnerEntity, string OwnerNavigation, bool Required);

    private ConcurrencyDependencyFacts(
        IReadOnlyDictionary<string, IReadOnlySet<string>> guardedCollections,
        IReadOnlyDictionary<(string Child, string Property), IReadOnlyList<OwnerDependency>> watchedChildProperties,
        IReadOnlyDictionary<string, IReadOnlySet<string>> mutableProperties) {
        _guardedCollections = guardedCollections;
        _watchedChildProperties = watchedChildProperties;
        _mutableProperties = mutableProperties;
    }

    private ConcurrencyDependencyFacts(Domain domain,
        IReadOnlyDictionary<string, IReadOnlySet<string>> guardedCollections,
        IReadOnlyDictionary<(string Child, string Property), IReadOnlyList<OwnerDependency>> watchedChildProperties,
        IReadOnlyDictionary<string, IReadOnlySet<string>> mutableProperties)
        : this(guardedCollections, watchedChildProperties, mutableProperties) {
        _domain = domain;
    }

    internal static ConcurrencyDependencyFacts For(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        return Cache.GetValue(domain, Build);
    }

    /// <summary>True when <paramref name="relationshipName"/> is a collection that some guard, policy,
    /// condition or read of <paramref name="entityName"/> inspects.</summary>
    internal bool IsGuardedCollection(string entityName, string relationshipName) =>
        _guardedCollections.TryGetValue(entityName, out var names) && names.Contains(relationshipName);

    internal IReadOnlyList<OwnerDependency> DependenciesForMutation(string childEntity, string propertyName) =>
        _watchedChildProperties.TryGetValue((childEntity, propertyName), out var dependencies)
            ? dependencies
            : [];

    /// <summary>Version requirements for every other entity read through a singular navigation in
    /// <paramref name="expression"/>, emitted at the guard or policy body's entry. Each navigation hop on a
    /// path is a read dependency (including the final entity and same-type parent links), and the guard
    /// checks every hop's nullability before requiring its version.</summary>
    internal IReadOnlyList<Node> CrossEntityVersionStatements(
        Entity entity, DomainExpression expression, IReadOnlySet<string>? parameterNames = null,
        IReadOnlyDictionary<string, (string EntityName, bool Required)>? parameterEntityTypes = null) {
        var dependencies = new Dictionary<string, IReadOnlyList<VersionHop>>(StringComparer.Ordinal);
        void Add(IReadOnlyList<VersionHop> path) {
            if (path.Count == 0)
                return;
            dependencies.TryAdd(DomainExpressionLoweringPass.ExpressionKey(path[^1].Member), path);
        }
        void Visit(DomainExpression current, Entity scope, Node subject, IReadOnlyList<VersionHop> path) {
            switch (current) {
                case RelationshipNavigation navigation:
                    if (parameterNames?.Contains(navigation.RelationshipName) == true) {
                        if (parameterEntityTypes?.TryGetValue(navigation.RelationshipName, out var parameter) == true) {
                            var parameterNode = (Node)new Parameter(navigation.RelationshipName);
                            var parameterHop = new VersionHop(parameterNode, parameter.Required);
                            var parameterPath = new List<VersionHop>(path.Count + 1);
                            parameterPath.AddRange(path);
                            parameterPath.Add(parameterHop);
                            Add(parameterPath);
                            var target = scope;
                            var targetSubject = parameterNode;
                            if (!string.Equals(parameter.EntityName, scope.Name, StringComparison.Ordinal)) {
                                // The parameter's entity is resolved from the map by the caller; encode it in the hop name.
                                target = EntityFor(parameter.EntityName) ?? scope;
                            }
                            Visit(navigation.TargetProperty, target, targetSubject, parameterPath);
                        }
                        else {
                            Visit(navigation.TargetProperty, scope, subject, path);
                        }
                        return;
                    }
                    var relationship = scope.Navigations.FirstOrDefault(navigationItem =>
                        string.Equals(navigationItem.Name, navigation.RelationshipName, StringComparison.Ordinal));
                    if (relationship is not null && IsSingular(relationship)) {
                        var member = (Node)new Member(subject,
                            DomainModuleLowering.ToPascalCase(navigation.RelationshipName));
                        var hop = new VersionHop(member, relationship.IsRequiredToOne());
                        var nextPath = new List<VersionHop>(path.Count + 1);
                        nextPath.AddRange(path);
                        nextPath.Add(hop);
                        Add(nextPath);
                        var target = EntityFor(relationship.Target.TypeName) ?? scope;
                        Visit(navigation.TargetProperty, target, member, nextPath);
                        return;
                    }
                    Visit(navigation.TargetProperty, scope, subject, path);
                    return;
                case AnyExpr or AllExpr or NoneExpr or CountExpr or SumExpr:
                    return;
                default:
                    foreach (var child in current.Children)
                        if (child is DomainExpression nested)
                            Visit(nested, scope, subject, path);
                    return;
            }
        }
        Visit(expression, entity, new ThisReference(), []);
        return ToStatements(dependencies.Values);
    }

    /// <summary>Per-item version reads inside a collection quantifier body: when the body traverses a
    /// singular navigation (for example <c>line.product.discontinued</c>), the guard depends on the child
    /// item and every navigation hop it reads, so a concurrent mutation of that state conflicts.</summary>
    internal IReadOnlyList<Node> QuantifierReadVersionStatements(Entity scope, DomainExpression body, Node subject) {
        var dependencies = new Dictionary<string, IReadOnlyList<VersionHop>>(StringComparer.Ordinal);
        var hasNavigationRead = false;
        void Add(IReadOnlyList<VersionHop> path) {
            if (path.Count == 0)
                return;
            dependencies.TryAdd(DomainExpressionLoweringPass.ExpressionKey(path[^1].Member), path);
        }
        void Visit(DomainExpression current, Entity currentScope, Node currentSubject, IReadOnlyList<VersionHop> path) {
            switch (current) {
                case RelationshipNavigation navigation: {
                        var relationship = currentScope.Navigations.FirstOrDefault(navigationItem =>
                            string.Equals(navigationItem.Name, navigation.RelationshipName, StringComparison.Ordinal));
                        if (relationship is not null && IsSingular(relationship)) {
                            hasNavigationRead = true;
                            if (path.Count == 0)
                                Add([new VersionHop(currentSubject, true)]);
                            var member = (Node)new Member(currentSubject,
                                DomainModuleLowering.ToPascalCase(navigation.RelationshipName));
                            var hop = new VersionHop(member, relationship.IsRequiredToOne());
                            var nextPath = new List<VersionHop>(path.Count + 1);
                            if (path.Count == 0)
                                nextPath.Add(new VersionHop(currentSubject, true));
                            nextPath.AddRange(path);
                            nextPath.Add(hop);
                            Add(nextPath);
                            var target = EntityFor(relationship.Target.TypeName) ?? currentScope;
                            Visit(navigation.TargetProperty, target, member, nextPath);
                            return;
                        }
                        Visit(navigation.TargetProperty, currentScope, currentSubject, path);
                        return;
                    }
                case AnyExpr or AllExpr or NoneExpr or CountExpr or SumExpr:
                    return;
                default:
                    foreach (var child in current.Children)
                        if (child is DomainExpression nested)
                            Visit(nested, currentScope, currentSubject, path);
                    return;
            }
        }
        Visit(body, scope, subject, []);
        return hasNavigationRead ? ToStatements(dependencies.Values) : [];
    }

    private sealed record VersionHop(Node Member, bool Required);

    private static IReadOnlyList<Node> ToStatements(IEnumerable<IReadOnlyList<VersionHop>> paths) {
        var result = new List<Node>();
        foreach (var path in paths) {
            var call = new Invoke(
                new Member(new TypeReference("Poly.Runtime.ActionScope"), "RequireVersion"),
                path[^1].Member);
            Node? condition = null;
            var hitOptional = false;
            for (var i = 0; i < path.Count; i++) {
                var hop = path[i];
                if (!hop.Required)
                    hitOptional = true;
                if (!hitOptional)
                    continue;
                var guard = new NotEqual(hop.Member, new Constant(null));
                condition = condition is null ? guard : new Poly.AbstractSyntax.Nodes.And(condition, guard);
            }
            result.Add(condition is null
                ? call
                : new IfStatement(condition, new Block([call])));
        }
        return result;
    }

    private Entity? EntityFor(string name) => _domain!.Types.OfType<Entity>()
        .FirstOrDefault(entity => string.Equals(entity.Name, name, StringComparison.Ordinal));

    /// <summary>True when <paramref name="expression"/> reads a property some effect of
    /// <paramref name="entity"/> assigns, or a collection navigation (appendable state). Immutable
    /// construction inputs and singular links do not make a guard depend on mutable state.</summary>
    internal bool ExpressionReadsMutableState(
        Entity entity, DomainExpression expression, HashSet<(string Entity, string Policy)>? visiting = null) {
        switch (expression) {
            case AnyExpr or AllExpr or NoneExpr or CountExpr or SumExpr or Exists or NotExists:
                return true;
            case RelationshipNavigation:
                return false;
            case PropertyAccess property:
                if (_mutableProperties.TryGetValue(entity.Name, out var mutable)
                    && mutable.Contains(property.Name))
                    return true;
                var navigation = entity.Navigations.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
                if (navigation is not null)
                    return IsCollection(navigation);
                var policy = entity.Policies.FirstOrDefault(candidate =>
                    !candidate.IsInlineGuard
                    && string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
                if (policy is not null) {
                    visiting ??= [];
                    return visiting.Add((entity.Name, policy.Name))
                        && ExpressionReadsMutableState(entity, policy.Expression, visiting);
                }
                return false;
            default:
                foreach (var child in expression.Children.OfType<DomainExpression>())
                    if (ExpressionReadsMutableState(entity, child, visiting))
                        return true;
                return false;
        }
    }

    internal bool PoliciesReadMutableState(Entity entity, IEnumerable<Policy> policies) =>
        policies.Any(policy => ExpressionReadsMutableState(entity, policy.Expression));

    /// <summary>True when any policy guard or effect expression of <paramref name="action"/>
    /// reads a mutable property or collection of <paramref name="entity"/>.</summary>
    internal bool ActionReadsMutableState(Entity entity, Poly.DomainModeling.Ontology.Action action) {
        if (PoliciesReadMutableState(entity, action.Policies))
            return true;
        return EffectsReadMutableState(entity, action.Effects);
    }

    private bool EffectsReadMutableState(Entity entity, IEnumerable<Effect> effects) {
        foreach (var effect in effects) {
            switch (effect) {
                case AssignEffect assign:
                    if (ExpressionReadsMutableState(entity, assign.Value))
                        return true;
                    break;
                case CompositeEffect composite:
                    if (EffectsReadMutableState(entity, composite.Effects))
                        return true;
                    break;
                case ConditionalEffect conditional:
                    if (ExpressionReadsMutableState(entity, conditional.Condition)
                        || EffectsReadMutableState(entity, conditional.ThenEffects)
                        || (conditional.ElseEffects is { Count: > 0 } otherwise
                            && EffectsReadMutableState(entity, otherwise)))
                        return true;
                    break;
                case ForEachEffect:
                case ForEachInvokeEffect:
                    // The lowering registers RequireCollection (and its version) for this loop.
                    break;
                case CreateEntityInstance create:
                    if (create.Initializers.Any(binding =>
                            ExpressionReadsMutableState(entity, binding.Expression)))
                        return true;
                    break;
                case CreateEntityInRelationshipEffect createIn:
                    if (createIn.Initializers.Any(binding =>
                            ExpressionReadsMutableState(entity, binding.Expression)))
                        return true;
                    break;
                case InvokeActionEffect invoke:
                    if (invoke.ParameterBindings.Any(binding =>
                            ExpressionReadsMutableState(entity, binding.Expression)))
                        return true;
                    break;
                case StageTransitionEffect or LinkEffect or UnlinkEffect:
                    break;
            }
        }
        return false;
    }

    /// <summary>Guard-like expressions of an action's effects (the conditions and loop filters),
    /// for cross-entity read dependencies registered before the body runs.</summary>
    internal IEnumerable<DomainExpression> ActionEffectConditions(Poly.DomainModeling.Ontology.Action action) {
        foreach (var effect in action.Effects)
            foreach (var expression in ConditionsOf(effect))
                yield return expression;

        static IEnumerable<DomainExpression> ConditionsOf(Effect effect) {
            switch (effect) {
                case ConditionalEffect conditional:
                    yield return conditional.Condition;
                    foreach (var nested in conditional.ThenEffects.Concat(conditional.ElseEffects ?? []))
                        foreach (var expression in ConditionsOf(nested))
                            yield return expression;
                    break;
                case CompositeEffect composite:
                    foreach (var nested in composite.Effects)
                        foreach (var expression in ConditionsOf(nested))
                            yield return expression;
                    break;
                case ForEachEffect forEach when forEach.Where is not null:
                    yield return forEach.Where;
                    break;
            }
        }
    }
    /// <summary>Version requirements on the owner(s) whose collection quantifier reads
    /// <paramref name="propertyName"/> on <paramref name="child"/>, emitted before a child mutation.</summary>
    internal IReadOnlyList<Node> ChildMutationVersionStatements(Entity child, string propertyName) =>
        [.. DependenciesForMutation(child.Name, propertyName)
            .Select(dependency => {
                var member = (Node)new Member(new ThisReference(),
                    DomainModuleLowering.ToPascalCase(dependency.OwnerNavigation));
                return VersionStatement(member, dependency.Required);
            })];

    private static Node VersionStatement(Node member, bool required) {
        var call = new Invoke(
            new Member(new TypeReference("Poly.Runtime.ActionScope"), "RequireVersion"),
            member);
        return required
            ? call
            : new IfStatement(
                new NotEqual(member, new Constant(null)),
                new Block([call]));
    }

    private static bool IsSingular(Relationship relationship) =>
        relationship.Cardinality is RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne;

    private static bool IsCollection(Relationship relationship) =>
        relationship.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;

    private static ConcurrencyDependencyFacts Build(Domain domain) {
        var entities = domain.Types.OfType<Entity>()
            .ToDictionary(entity => entity.Name, StringComparer.Ordinal);
        var guarded = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var watched = new Dictionary<(string Child, string Property), List<OwnerDependency>>();

        void AddGuarded(Entity reader, string relationshipName) {
            if (!guarded.TryGetValue(reader.Name, out var set))
                guarded[reader.Name] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(relationshipName);
        }

        void AddWatched(Entity owner, Relationship collection, Entity child, string propertyName) {
            var ownerNavigation = DomainModuleLowering.OwnerNavigationOf(child, collection);
            if (ownerNavigation is null)
                return;
            var key = (child.Name, propertyName);
            if (!watched.TryGetValue(key, out var list))
                watched[key] = list = [];
            if (!list.Any(existing => string.Equals(existing.OwnerNavigation, ownerNavigation.Name, StringComparison.Ordinal)
                    && string.Equals(existing.OwnerEntity, owner.Name, StringComparison.Ordinal)))
                list.Add(new OwnerDependency(owner.Name, ownerNavigation.Name, ownerNavigation.IsRequiredToOne()));
        }

        void CollectPropertyReads(DomainExpression expression, Entity scope, List<string> into,
            HashSet<string>? visitingPolicies = null) {
            switch (expression) {
                case PropertyAccess access:
                    if (scope.Properties.Any(property =>
                            string.Equals(property.Name, access.Name, StringComparison.Ordinal)))
                        into.Add(access.Name);
                    else if (scope.Policies.FirstOrDefault(policy =>
                            string.Equals(policy.Name, access.Name, StringComparison.Ordinal)) is { } childPolicy) {
                        visitingPolicies ??= new HashSet<string>(StringComparer.Ordinal);
                        if (visitingPolicies.Add(childPolicy.Name))
                            CollectPropertyReads(childPolicy.Expression, scope, into, visitingPolicies);
                    }
                    return;
                case RelationshipNavigation:
                case AnyExpr or AllExpr or NoneExpr or CountExpr or SumExpr:
                    return;
                default:
                    foreach (var child in expression.Children)
                        if (child is DomainExpression nested)
                            CollectPropertyReads(nested, scope, into, visitingPolicies);
                    return;
            }
        }

        void RecordCollectionRead(Entity owner, Relationship collection, DomainExpression? body, Entity? child) {
            if (!IsCollection(collection))
                return;
            AddGuarded(owner, collection.Name);
            if (child is null)
                return;
            if (body is not null) {
                var properties = new List<string>();
                CollectPropertyReads(body, child, properties);
                foreach (var propertyName in properties.Distinct(StringComparer.Ordinal))
                    AddWatched(owner, collection, child, propertyName);
            }
        }

        void CollectEffectReads(IEnumerable<Effect> effects, Entity scope, List<string> into) {
            foreach (var effect in effects) {
                switch (effect) {
                    case AssignEffect assign:
                        CollectPropertyReads(assign.Target, scope, into);
                        CollectPropertyReads(assign.Value, scope, into);
                        break;
                    case CompositeEffect composite:
                        CollectEffectReads(composite.Effects, scope, into);
                        break;
                    case ConditionalEffect conditional:
                        CollectPropertyReads(conditional.Condition, scope, into);
                        CollectEffectReads(conditional.ThenEffects, scope, into);
                        if (conditional.ElseEffects is { Count: > 0 } elseEffects)
                            CollectEffectReads(elseEffects, scope, into);
                        break;
                    case CreateEntityInstance create:
                        foreach (var binding in create.Initializers)
                            CollectPropertyReads(binding.Expression, scope, into);
                        break;
                    case CreateEntityInRelationshipEffect createIn:
                        foreach (var binding in createIn.Initializers)
                            CollectPropertyReads(binding.Expression, scope, into);
                        break;
                    case InvokeActionEffect invoke:
                        foreach (var binding in invoke.ParameterBindings)
                            CollectPropertyReads(binding.Expression, scope, into);
                        break;
                }
            }
        }

        void ScanEffects(IEnumerable<Effect> effects, Entity scope) {
            foreach (var effect in effects) {
                switch (effect) {
                    case AssignEffect assign:
                        ScanExpression(assign.Target, scope);
                        ScanExpression(assign.Value, scope);
                        break;
                    case CompositeEffect composite:
                        ScanEffects(composite.Effects, scope);
                        break;
                    case ConditionalEffect conditional:
                        ScanExpression(conditional.Condition, scope);
                        ScanEffects(conditional.ThenEffects, scope);
                        if (conditional.ElseEffects is { Count: > 0 } elseEffects)
                            ScanEffects(elseEffects, scope);
                        break;
                    case CreateEntityInstance create:
                        foreach (var binding in create.Initializers)
                            ScanExpression(binding.Expression, scope);
                        break;
                    case CreateEntityInRelationshipEffect createIn:
                        foreach (var binding in createIn.Initializers)
                            ScanExpression(binding.Expression, scope);
                        break;
                    case ForEachEffect forEach: {
                            var relation = scope.Navigations.FirstOrDefault(candidate =>
                                string.Equals(candidate.Name, forEach.RelationshipName, StringComparison.Ordinal));
                            if (relation is not null && entities.TryGetValue(relation.Target.TypeName, out var child)) {
                                RecordCollectionRead(scope, relation, forEach.Where, child);
                                var bodyProperties = new List<string>();
                                CollectEffectReads(forEach.Body, child, bodyProperties);
                                foreach (var propertyName in bodyProperties.Distinct(StringComparer.Ordinal))
                                    AddWatched(scope, relation, child, propertyName);
                                if (forEach.Where is not null)
                                    ScanExpression(forEach.Where, child);
                                ScanEffects(forEach.Body, child);
                            }
                            break;
                        }
                    case ForEachInvokeEffect forEachInvoke: {
                            var relation = scope.Navigations.FirstOrDefault(candidate =>
                                string.Equals(candidate.Name, forEachInvoke.RelationshipName, StringComparison.Ordinal));
                            if (relation is not null && entities.TryGetValue(relation.Target.TypeName, out var child)) {
                                RecordCollectionRead(scope, relation, null, child);
                                if (forEachInvoke.Predicate is ForEachNamedPolicy named
                                    && child.Policies.FirstOrDefault(policy =>
                                        string.Equals(policy.Name, named.PolicyName, StringComparison.Ordinal)) is { } policy) {
                                    var properties = new List<string>();
                                    CollectPropertyReads(policy.Expression, child, properties);
                                    foreach (var propertyName in properties.Distinct(StringComparer.Ordinal))
                                        AddWatched(scope, relation, child, propertyName);
                                }
                            }
                            foreach (var binding in forEachInvoke.ParameterBindings)
                                ScanExpression(binding.Expression, scope);
                            break;
                        }
                    case InvokeActionEffect invoke:
                        foreach (var binding in invoke.ParameterBindings)
                            ScanExpression(binding.Expression, scope);
                        break;
                    case StageTransitionEffect or LinkEffect or UnlinkEffect:
                        break;
                }
            }
        }

        void ScanExpression(DomainExpression expression, Entity scope) {
            switch (expression) {
                case CountExpr count: {
                        var relation = scope.Navigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, count.RelationshipName, StringComparison.Ordinal));
                        if (relation is not null && entities.TryGetValue(relation.Target.TypeName, out var child))
                            RecordCollectionRead(scope, relation, count.Body, child);
                        if (count.Body is not null)
                            ScanExpression(count.Body, ChildScope(scope, count.RelationshipName));
                        return;
                    }
                case AnyExpr any: {
                        var relation = scope.Navigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, any.RelationshipName, StringComparison.Ordinal));
                        if (relation is not null && entities.TryGetValue(relation.Target.TypeName, out var child))
                            RecordCollectionRead(scope, relation, any.Body, child);
                        ScanExpression(any.Body, ChildScope(scope, any.RelationshipName));
                        return;
                    }
                case AllExpr all: {
                        var relation = scope.Navigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, all.RelationshipName, StringComparison.Ordinal));
                        if (relation is not null && entities.TryGetValue(relation.Target.TypeName, out var child))
                            RecordCollectionRead(scope, relation, all.Body, child);
                        ScanExpression(all.Body, ChildScope(scope, all.RelationshipName));
                        return;
                    }
                case NoneExpr none: {
                        var relation = scope.Navigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, none.RelationshipName, StringComparison.Ordinal));
                        if (relation is not null && entities.TryGetValue(relation.Target.TypeName, out var child))
                            RecordCollectionRead(scope, relation, none.Body, child);
                        ScanExpression(none.Body, ChildScope(scope, none.RelationshipName));
                        return;
                    }
                case SumExpr sum: {
                        var relation = scope.Navigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, sum.RelationshipName, StringComparison.Ordinal));
                        if (relation is not null && entities.TryGetValue(relation.Target.TypeName, out var child)) {
                            AddGuarded(scope, relation.Name);
                            AddWatched(scope, relation, child, sum.PropertyName);
                        }
                        return;
                    }
                case RelationshipNavigation navigation: {
                        var relation = scope.Navigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, navigation.RelationshipName, StringComparison.Ordinal));
                        if (relation is not null) {
                            if (IsCollection(relation))
                                AddGuarded(scope, relation.Name);
                            var target = ChildScope(scope, navigation.RelationshipName);
                            ScanExpression(navigation.TargetProperty, target);
                            return;
                        }
                        ScanExpression(navigation.TargetProperty, scope);
                        return;
                    }
                default:
                    foreach (var child in expression.Children)
                        if (child is DomainExpression nested)
                            ScanExpression(nested, scope);
                    return;
            }
        }

        Entity ChildScope(Entity scope, string relationshipName) {
            var relation = scope.Navigations.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal));
            return relation is not null && entities.TryGetValue(relation.Target.TypeName, out var target)
                ? target
                : scope;
        }

        foreach (var entity in entities.Values) {
            foreach (var policy in entity.Policies)
                ScanExpression(policy.Expression, entity);
            foreach (var action in entity.Actions) {
                foreach (var policy in action.Policies)
                    ScanExpression(policy.Expression, entity);
                ScanEffects(action.Effects, entity);
            }
            foreach (var subscription in entity.Subscriptions)
                ScanEffects(subscription.Effects, entity);
            foreach (var stage in entity.Stages) {
                foreach (var policy in stage.Policies)
                    ScanExpression(policy.Expression, entity);
                foreach (var action in stage.Actions) {
                    foreach (var policy in action.Policies)
                        ScanExpression(policy.Expression, entity);
                    ScanEffects(action.Effects, entity);
                }
                ScanEffects(stage.OnEntryEffects, entity);
                ScanEffects(stage.OnExitEffects, entity);
                foreach (var subscription in stage.Subscriptions)
                    ScanEffects(subscription.Effects, entity);
            }
        }

        return new ConcurrencyDependencyFacts(domain,
            guarded.ToDictionary(pair => pair.Key, pair => (IReadOnlySet<string>)pair.Value, StringComparer.Ordinal),
            watched.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<OwnerDependency>)pair.Value),
            entities.Values.ToDictionary(
                entity => entity.Name,
                entity => EntityStructureAnalyzer.ComputeAssignOnlyPropertyNames(entity),
                StringComparer.Ordinal));
    }
}
