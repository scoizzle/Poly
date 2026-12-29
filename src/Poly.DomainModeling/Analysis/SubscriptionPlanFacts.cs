using System.Text;

using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>One resolved relationship target for a subscription.</summary>
internal sealed record SubscriptionRelationshipResolution(
    Relationship Relationship,
    bool IsCrossDomain,
    ImportedContract? Contract,
    Entity? LocalTarget,
    ContractEntityKey? ContractKey,
    ContractEntitySurface? Surface,
    string ProducerDomainName,
    string? ProducerContractName,
    string ProducerEntityName,
    string ProducerKeyPropertyName,
    string? ReceiverKeyPropertyName,
    bool ReceiverRelationshipRequired,
    IReadOnlyList<string> StageNames,
    IReadOnlyList<string> ActionNames,
    IReadOnlyList<string> FieldNames,
    string? InitialStageName,
    string? Error);

internal enum SubscriptionObservableStatus {
    Resolved,
    Ambiguous,
    Missing,
    WrongEntity,
}

internal sealed record SubscriptionObservableResolution(
    SubscriptionObservableStatus Status,
    SubscriptionObservableKind Kind,
    string Name,
    bool FiresOnCreate,
    string? WrongEntityName);

/// <summary>
/// Shared subscriber-only resolution: a subscription names a relationship and one or more
/// observables on the relationship target. Each observable is either a stage entry or an action
/// completion on a local entity or on an imported public entity reached through a direct
/// relationship. Analysis, dispatch plans, metadata and inspection all read this one model.
/// </summary>
internal static class SubscriptionPlanFacts {
    public static bool TryResolveRelationship(
        Domain domain,
        Entity sourceEntity,
        string relationshipName,
        AnalysisContext? context,
        out SubscriptionRelationshipResolution resolution) {
        resolution = null!;
        if (string.IsNullOrWhiteSpace(relationshipName))
            return false;
        var relationship = sourceEntity.Navigations.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal));
        if (relationship is null)
            return false;

        var lookup = context?.GetTypeLookup();
        if (DirectRelationshipFacts.TryResolveTarget(domain, relationship, out var contract, out var key)) {
            if (!DirectRelationshipFacts.TryResolveDerivedKey(domain, relationship, context, out var derived)) {
                resolution = new SubscriptionRelationshipResolution(
                    relationship, true, contract, null, key, null,
                    ProducerDomainName(contract), contract.Name, key.Entity,
                    key.KeyFields.Count > 0 ? key.KeyFields[0].Name : "", null,
                    !relationship.IsOptional, [], [], [], null,
                    DirectRelationshipFacts.ExplainMissingDerivedKey(domain, relationship));
                return false;
            }
            var surface = contract.EntitySurfaces.FirstOrDefault(candidate =>
                string.Equals(candidate.Entity, key.Entity, StringComparison.Ordinal));
            var stages = surface?.Stages ?? [];
            var actions = surface?.Actions.Select(action => action.Name)
                .Distinct(StringComparer.Ordinal).ToList() ?? [];
            var fields = surface?.Fields.Select(field => field.Name).ToList() ?? [];
            var initial = surface?.InitialStage ?? stages.FirstOrDefault();
            resolution = new SubscriptionRelationshipResolution(
                relationship,
                true,
                contract,
                null,
                key,
                surface,
                ProducerDomainName(contract),
                contract.Name,
                key.Entity,
                key.KeyFields.Count > 0 ? key.KeyFields[0].Name : "",
                derived.Property.Name,
                !relationship.IsOptional,
                stages,
                actions,
                fields,
                initial,
                null);
            return true;
        }

        Entity? targetEntity = null;
        if (lookup is not null) {
            if (lookup.Types.TryGetValue(relationship.Target.TypeName, out var resolvedType)
                && resolvedType is Entity resolvedEntity)
                targetEntity = resolvedEntity;
        }
        else {
            targetEntity = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
                string.Equals(entity.Name, relationship.Target.TypeName, StringComparison.Ordinal));
        }
        if (targetEntity is not null) {
            var stages = targetEntity.Stages.Select(stage => stage.Name).ToList();
            var actions = targetEntity.Actions
                .Concat(targetEntity.Stages.SelectMany(stage => stage.Actions))
                .Select(action => action.Name)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var fields = DirectRelationshipFacts.GetProperties(domain, targetEntity, context)
                .Select(property => property.Name)
                .ToList();
            resolution = new SubscriptionRelationshipResolution(
                relationship,
                false,
                null,
                targetEntity,
                null,
                null,
                domain.Name,
                null,
                targetEntity.Name,
                LocalKeyPropertyName(domain, targetEntity, context),
                null,
                !relationship.IsOptional,
                stages,
                actions,
                fields,
                targetEntity.InitialStage?.Name,
                null);
            return true;
        }

        if (domain.ImportedContracts.Any(candidate =>
                candidate.Entities.Contains(relationship.Target.TypeName, StringComparer.Ordinal))) {
            resolution = new SubscriptionRelationshipResolution(
                relationship, true, null, null, null, null, "", null,
                relationship.Target.TypeName, "", null, !relationship.IsOptional,
                [], [], [], null,
                $"Relationship '{relationship.Name}' on entity '{sourceEntity.Name}' targets imported entity '{relationship.Target.TypeName}', but no public keyed contract entity matches it. Direct cross-domain relationships require a public keyed entity from an imported contract.");
            return false;
        }

        resolution = new SubscriptionRelationshipResolution(
            relationship, false, null, null, null, null, "", null,
            relationship.Target.TypeName, "", null, !relationship.IsOptional,
            [], [], [], null,
            $"target entity '{relationship.Target.TypeName}' does not exist in the domain.");
        return false;
    }

    public static SubscriptionObservableResolution ResolveObservable(
        Domain domain,
        SubscriptionRelationshipResolution relation,
        Entity? consumerEntity,
        string name) {
        var isStage = relation.StageNames.Contains(name, StringComparer.Ordinal);
        var isAction = relation.ActionNames.Contains(name, StringComparer.Ordinal);
        if (isStage && isAction) {
            // A stage-shaped action named after the stage it transitions into is the existing
            // lifecycle-action convention (`Overdue: action { transition to Overdue }`); the
            // legacy stage subscription keeps resolving the stage. A collision without that
            // transition shape is a genuine ambiguity and is refused.
            if (relation.LocalTarget is { } local
                && local.Actions.Concat(local.Stages.SelectMany(stage => stage.Actions))
                    .Where(action => string.Equals(action.Name, name, StringComparison.Ordinal))
                    .Any(action => ActionTransitionsTo(action, name)))
                return new SubscriptionObservableResolution(
                    SubscriptionObservableStatus.Resolved,
                    SubscriptionObservableKind.Stage,
                    name,
                    string.Equals(name, relation.InitialStageName, StringComparison.Ordinal),
                    null);
            return new SubscriptionObservableResolution(
                SubscriptionObservableStatus.Ambiguous, SubscriptionObservableKind.Stage, name, false, null);
        }
        if (isStage)
            return new SubscriptionObservableResolution(
                SubscriptionObservableStatus.Resolved,
                SubscriptionObservableKind.Stage,
                name,
                string.Equals(name, relation.InitialStageName, StringComparison.Ordinal),
                null);
        if (isAction)
            return new SubscriptionObservableResolution(
                SubscriptionObservableStatus.Resolved, SubscriptionObservableKind.Action, name, false, null);

        // The observable exists, but on another entity: wrong-entity refusal.
        var wrongEntity = FindWrongEntity(domain, relation, consumerEntity, name);
        if (wrongEntity is not null)
            return new SubscriptionObservableResolution(
                SubscriptionObservableStatus.WrongEntity, SubscriptionObservableKind.Stage, name, false, wrongEntity);
        return new SubscriptionObservableResolution(
            SubscriptionObservableStatus.Missing, SubscriptionObservableKind.Stage, name, false, null);
    }

    private static bool ActionTransitionsTo(Action action, string stageName) {
        static bool Walk(Effect effect, string stageName) => effect switch {
            StageTransitionEffect transition => string.Equals(
                transition.TargetStage.StageName, stageName, StringComparison.Ordinal),
            ConditionalEffect conditional => conditional.ThenEffects.Any(e => Walk(e, stageName))
                || (conditional.ElseEffects?.Any(e => Walk(e, stageName)) ?? false),
            CompositeEffect composite => composite.Effects.Any(e => Walk(e, stageName)),
            ForEachEffect forEach => forEach.Body.Any(e => Walk(e, stageName)),
            _ => false,
        };
        return action.Effects.Any(effect => Walk(effect, stageName));
    }

    private static string? FindWrongEntity(
        Domain domain,
        SubscriptionRelationshipResolution relation,
        Entity? consumerEntity,
        string name) {
        if (relation.IsCrossDomain) {
            if (relation.Contract is { } contract) {
                foreach (var surface in contract.EntitySurfaces) {
                    if (string.Equals(surface.Entity, relation.ProducerEntityName, StringComparison.Ordinal))
                        continue;
                    if (surface.Stages.Contains(name, StringComparer.Ordinal)
                        || surface.Actions.Any(action => string.Equals(action.Name, name, StringComparison.Ordinal)))
                        return surface.Entity;
                }
            }
        }
        foreach (var entity in domain.Types.OfType<Entity>()) {
            if (ReferenceEquals(entity, relation.LocalTarget)
                || string.Equals(entity.Name, relation.ProducerEntityName, StringComparison.Ordinal)
                && !relation.IsCrossDomain)
                continue;
            if (entity.Stages.Any(stage => string.Equals(stage.Name, name, StringComparison.Ordinal))
                || entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions))
                    .Any(action => string.Equals(action.Name, name, StringComparison.Ordinal)))
                return entity.Name;
        }
        return null;
    }

    public static IReadOnlyList<string> CollectCarriedFields(
        StageSubscription subscription,
        SubscriptionRelationshipResolution relation) {
        var peerBinding = subscription.PeerBinding;
        var relationshipName = subscription.RelationshipName;
        if (string.IsNullOrEmpty(peerBinding) && string.IsNullOrEmpty(relationshipName))
            return [];
        var fieldNames = new HashSet<string>(relation.FieldNames, StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var effect in subscription.Effects)
            WalkEffect(effect, expr => CollectFields(expr, peerBinding, relationshipName, fieldNames, found));
        return found.OrderBy(name => name, StringComparer.Ordinal).ToList();
    }

    private static void WalkEffect(Effect effect, Action<DomainExpression> visit) {
        switch (effect) {
            case AssignEffect assign:
                visit(assign.Target);
                visit(assign.Value);
                break;
            case StageTransitionEffect:
                break;
            case CreateEntityInstance create:
                foreach (var initializer in create.Initializers)
                    visit(initializer.Expression);
                break;
            case CreateEntityInRelationshipEffect createIn:
                foreach (var initializer in createIn.Initializers)
                    visit(initializer.Expression);
                break;
            case InvokeActionEffect invoke:
                foreach (var binding in invoke.ParameterBindings)
                    visit(binding.Expression);
                break;
            case ConditionalEffect conditional:
                visit(conditional.Condition);
                foreach (var nested in conditional.ThenEffects)
                    WalkEffect(nested, visit);
                if (conditional.ElseEffects is not null)
                    foreach (var nested in conditional.ElseEffects)
                        WalkEffect(nested, visit);
                break;
            case CompositeEffect composite:
                foreach (var nested in composite.Effects)
                    WalkEffect(nested, visit);
                break;
            case ForEachEffect forEach:
                if (forEach.Where is not null)
                    visit(forEach.Where);
                foreach (var nested in forEach.Body)
                    WalkEffect(nested, visit);
                break;
            case ForEachInvokeEffect forEachInvoke:
                foreach (var binding in forEachInvoke.ParameterBindings)
                    visit(binding.Expression);
                break;
            case LinkEffect link:
                visit(link.Target);
                break;
            case UnlinkEffect unlink:
                visit(unlink.Target);
                break;
        }
    }

    private static void CollectFields(
        DomainExpression expression,
        string? peerBinding,
        string relationshipName,
        HashSet<string> fieldNames,
        HashSet<string> found) {
        switch (expression) {
            case RelationshipNavigation navigation:
                if (string.Equals(navigation.RelationshipName, peerBinding, StringComparison.Ordinal)
                    || string.Equals(navigation.RelationshipName, relationshipName, StringComparison.Ordinal)) {
                    CollectPeerTargetFields(navigation.TargetProperty, fieldNames, found);
                    return;
                }
                foreach (var child in navigation.Children.OfType<DomainExpression>())
                    CollectFields(child, peerBinding, relationshipName, fieldNames, found);
                return;
            case MemberAccess member: {
                    var root = MemberAccessRootName(member);
                    if (string.Equals(root, peerBinding, StringComparison.Ordinal)
                        || string.Equals(root, relationshipName, StringComparison.Ordinal)) {
                        if (member.Target is PropertyAccess or ParameterAccess or MemberAccess) {
                            if (fieldNames.Count == 0 || fieldNames.Contains(member.MemberName))
                                found.Add(member.MemberName);
                        }
                        return;
                    }
                    if (member.Target is DomainExpression target)
                        CollectFields(target, peerBinding, relationshipName, fieldNames, found);
                    return;
                }
            case PropertyAccess:
            case ParameterAccess:
            case Literal:
                return;
            default:
                foreach (var child in expression.Children.OfType<DomainExpression>())
                    CollectFields(child, peerBinding, relationshipName, fieldNames, found);
                return;
        }
    }

    private static void CollectPeerTargetFields(
        DomainExpression expression,
        HashSet<string> fieldNames,
        HashSet<string> found) {
        switch (expression) {
            case PropertyAccess property:
                if (fieldNames.Count == 0 || fieldNames.Contains(property.Name))
                    found.Add(property.Name);
                return;
            case MemberAccess member:
                if (member.Target is PropertyAccess or ParameterAccess or MemberAccess
                    && (fieldNames.Count == 0 || fieldNames.Contains(member.MemberName)))
                    found.Add(member.MemberName);
                return;
            default:
                foreach (var child in expression.Children.OfType<DomainExpression>())
                    CollectPeerTargetFields(child, fieldNames, found);
                return;
        }
    }

    private static string? MemberAccessRootName(DomainExpression expression) => expression switch {
        PropertyAccess property => property.Name,
        ParameterAccess parameter => parameter.Name,
        MemberAccess member => MemberAccessRootName(member.Target),
        _ => null,
    };

    public static string StructuralKey(StageSubscription subscription) {
        var sb = new StringBuilder();
        sb.Append(subscription.RelationshipName).Append('\u001f');
        sb.Append(subscription.Quantifier).Append('\u001f');
        sb.Append(subscription.PeerBinding ?? "").Append('\u001f');
        foreach (var name in subscription.StageNames.Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal))
            sb.Append(name).Append(',');
        sb.Append('\u001f');
        foreach (var effect in subscription.Effects)
            sb.Append(EffectKey(effect)).Append(';');
        return sb.ToString();
    }

    public static string HandlerKey(StageSubscription subscription) {
        var sb = new StringBuilder();
        sb.Append(subscription.RelationshipName).Append('\u001f');
        sb.Append(subscription.Quantifier).Append('\u001f');
        sb.Append(subscription.PeerBinding ?? "").Append('\u001f');
        foreach (var name in subscription.StageNames.Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal))
            sb.Append(name).Append(',');
        return sb.ToString();
    }

    private static string EffectKey(Effect effect) {
        static string Expr(DomainExpression expression) => StructuralExpressionPrinter.PrintExpression(expression);
        static string Bindings(IReadOnlyList<PropertyBinding> bindings) =>
            string.Join(",", bindings.Select(binding => $"{binding.PropertyName}:{Expr(binding.Expression)}"));
        static string Effects(IReadOnlyList<Effect> effects) => string.Join(";", effects.Select(EffectKey));
        return effect switch {
            AssignEffect assign => $"assign({Expr(assign.Target)}={Expr(assign.Value)})",
            StageTransitionEffect transition => $"transition({transition.TargetStage.StageName})",
            CreateEntityInstance create =>
                $"create({create.Type.TypeName},{create.RelationshipName ?? ""},{Bindings(create.Initializers)})",
            CreateEntityInRelationshipEffect createIn =>
                $"create-in({createIn.RelationshipName},{Bindings(createIn.Initializers)})",
            InvokeActionEffect invoke =>
                $"invoke({invoke.TargetRelationship ?? ""},{invoke.ActionName},{Bindings(invoke.ParameterBindings)})",
            ConditionalEffect conditional =>
                $"if({Expr(conditional.Condition)}):{{{Effects(conditional.ThenEffects)}}}" +
                (conditional.ElseEffects is null ? "" : $"else{{{Effects(conditional.ElseEffects)}}}"),
            CompositeEffect composite => $"composite({Effects(composite.Effects)})",
            ForEachEffect forEach =>
                $"for({forEach.BinderName},{forEach.RelationshipName},{(forEach.Where is null ? "" : Expr(forEach.Where))}):{{{Effects(forEach.Body)}}}",
            ForEachInvokeEffect forEachInvoke =>
                $"for-invoke({forEachInvoke.RelationshipName},{forEachInvoke.BinderName},{forEachInvoke.Predicate},{forEachInvoke.ActionName},{Bindings(forEachInvoke.ParameterBindings)})",
            LinkEffect link => $"link({link.RelationshipName},{Expr(link.Target)})",
            UnlinkEffect unlink => $"unlink({unlink.RelationshipName},{Expr(unlink.Target)})",
            _ => effect.GetType().Name,
        };
    }

    private static string ProducerDomainName(ImportedContract contract) =>
        string.IsNullOrWhiteSpace(contract.SourceIdentifier)
            ? contract.UsesId ?? contract.Name
            : contract.SourceIdentifier;

    private static string LocalKeyPropertyName(Domain domain, Entity entity, AnalysisContext? context) {
        var properties = DirectRelationshipFacts.GetProperties(domain, entity, context);
        foreach (var key in entity.KeyProperties) {
            if (properties.Any(property => string.Equals(property.Name, key, StringComparison.Ordinal)))
                return key;
        }
        if (properties.Any(property => string.Equals(property.Name, "Id", StringComparison.Ordinal)))
            return "Id";
        return "";
    }
}
