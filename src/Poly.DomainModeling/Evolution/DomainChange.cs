using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Interpretation.Contracts;

using Action = Poly.DomainModeling.Ontology.Action;
using PrimitiveType = Poly.DomainModeling.Ontology.PrimitiveType;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Evolution;

/// <summary>
/// Base type for changes that can be applied through the evolution layer.
/// 
/// In the MVP we support both a small native DomainChange hierarchy and (where needed)
/// an adapter over the legacy DomainMutationIntent types for MCP compatibility.
/// 
/// Each change is responsible for:
/// - Applying itself to a mutable DomainMutationContext.
/// - Describing itself for traces.
/// </summary>
public abstract record DomainChange {
    /// <summary>
    /// Applies this change against the given mutable context.
    /// This is the efficient path used for bulk application.
    /// </summary>
    internal abstract void ApplyTo(DomainMutationContext context);

    /// <summary>
    /// Returns a human-readable description of this change (used for traces).
    /// </summary>
    internal abstract string GetDescription();

    // ── Static helpers for common ApplyTo patterns ────────────────

    /// <summary>
    /// Adds an item to the context Types collection and marks it as modified.
    /// Shape A: direct add.
    /// </summary>
    internal static void AddToTypes(DomainMutationContext context, DomainType type) {
        context.Types.Add(type);
        context.ModifiedNodes.Add(type);
    }

    /// <summary>
    /// Removes all matching items from a list. Fails via <see cref="DomainMutationContext.RequireTarget"/> if none removed.
    /// Shape B: remove with guard.
    /// </summary>
    internal static void RemoveAllWithGuard<T>(
        DomainMutationContext context, List<T> list, Func<T, bool> match, string notFoundMessage) {
        var removed = list.RemoveAll(t => match(t));
        if (removed == 0)
            context.RequireTarget(false, notFoundMessage);
    }

    /// <summary>
    /// Removes a named child from an entity's collection with an existence pre-check.
    /// Checks if the child exists first; if not, reports target missing.
    /// Otherwise delegates to the update lambda.
    /// </summary>
    internal static void RemoveFromEntity<T>(
        DomainMutationContext context,
        string entityName,
        Func<Entity, IReadOnlyList<T>> getChildren,
        Func<Entity, IReadOnlyList<T>, Entity> rebuild,
        Func<T, bool> match,
        string childTypeLabel,
        string childName) {
        var entity = context.FindEntity(entityName);
        if (entity is not null && !getChildren(entity).Any(match)) {
            context.RequireTarget(false, $"'{childName}' not found on {childTypeLabel} '{entityName}' — nothing to remove");
            return;
        }
        context.ReplaceInEntity(entityName, _ => true, e => rebuild(e, getChildren(e).Where(i => !match(i)).ToList()),
            $"Entity '{entityName}' not found — cannot remove {childTypeLabel} child '{childName}'");
    }
}

/// <summary>
/// Adds a new top-level Entity with the given name and initial properties.
/// </summary>
public sealed record AddEntityChange(
    string Name,
    IReadOnlyList<Property> InitialProperties,
    Visibility Visibility = Visibility.Private
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        TermFacetGuard.ValidateFacets(InitialProperties.SelectMany(p => p.Facets));
        AddToTypes(context, new Entity(Name, InitialProperties, [], [], []) { Visibility = Visibility });
    }

    internal override string GetDescription() => $"Add Entity '{Name}'";
}

/// <summary>
/// Sets an Entity's key designation (#405): the names of its own properties or singular navigations
/// that together are its domain identity. The names are not checked here; analysis rejects a
/// malformed designation.
/// </summary>
public sealed record SetEntityKeyChange(
    string EntityName,
    IReadOnlyList<string> KeyProperties
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.ReplaceInEntity(EntityName, _ => true, e => e with { KeyProperties = KeyProperties },
            $"Entity '{EntityName}' not found — cannot set key");
    }

    internal override string GetDescription() => $"Set key({string.Join(", ", KeyProperties)}) on Entity '{EntityName}'";
}

/// <summary>
/// Sets an Entity's initial-stage designation (#675): the stage name a new instance starts in. The
/// name is resolved by <see cref="Ontology.EntityStages.InitialStage"/> and checked by analysis, not
/// here; a name that matches no stage falls back to the first declared stage and is reported.
/// </summary>
public sealed record SetEntityInitialStageChange(
    string EntityName,
    string StageName
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.ReplaceInEntity(EntityName, _ => true, e => e with { InitialStageName = StageName },
            $"Entity '{EntityName}' not found — cannot set initial stage");
    }

    internal override string GetDescription() => $"Set initial({StageName}) on Entity '{EntityName}'";
}

/// <summary>
/// Sets an Entity's actor metadata (#1504): its principal key and claim properties. Names are not
/// checked here; analysis rejects malformed actor metadata.
/// </summary>
public sealed record SetEntityActorChange(
    string EntityName,
    ActorMetadata Actor
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        IReadOnlyList<string> keys = string.IsNullOrWhiteSpace(Actor.PrincipalKeyProperty) ? [] : [Actor.PrincipalKeyProperty];
        context.ReplaceInEntity(EntityName, _ => true, e => e with { Actor = Actor, KeyProperties = keys },
            $"Entity '{EntityName}' not found — cannot set actor");
    }

    internal override string GetDescription() => $"Set actor on Entity '{EntityName}'";
}

public sealed record RemoveEntityChange(
    string Name
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        RemoveAllWithGuard(context, context.Types,
            t => t is Entity e && string.Equals(e.Name, Name, StringComparison.Ordinal),
            $"Entity '{Name}' not found — nothing to remove");
    }

    internal override string GetDescription() => $"RemoveEntity({Name})";
}

/// <summary>
/// Adds a single property to an existing Entity.
/// </summary>
public sealed record AddPropertyToEntityChange(
    string EntityName,
    Property Property
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        TermFacetGuard.ValidateFacets(Property.Facets);
        context.AppendChildToEntity(EntityName, e => e.Properties, (e, props) => e with { Properties = props }, Property,
            $"Entity '{EntityName}' not found — cannot add property '{Property.Name}'");
    }

    internal override string GetDescription() => $"Add property '{Property.Name}' ({Property.Type.TypeName}) to Entity '{EntityName}'";
}

public sealed record RemovePropertyFromEntityChange(
    string EntityName,
    string PropertyName
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        RemoveFromEntity(context, EntityName,
            e => e.Properties,
            (e, props) => e with { Properties = props },
            p => string.Equals(p.Name, PropertyName, StringComparison.Ordinal),
            "Entity", PropertyName);
    }

    internal override string GetDescription() => $"RemoveProperty({EntityName}.{PropertyName})";
}

/// <summary>
/// Adds a new Stage to an Entity (MVP: no parent, no initial actions/policies/effects).
/// </summary>
public sealed record AddStageChange(
    string EntityName,
    string Name
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.AppendChildToEntity(EntityName, e => e.Stages,
                (e, stages) => e with { Stages = stages }, new Stage(Name, [], [], [], []),
            $"Entity '{EntityName}' not found — cannot add stage '{Name}'");
    }

    internal override string GetDescription() => $"Add Stage '{Name}' to Entity '{EntityName}'";
}

public sealed record RemoveStageChange(
    string EntityName,
    string Name
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        RemoveFromEntity(context, EntityName,
            e => e.Stages,
            (e, stages) => e with { Stages = stages },
            s => string.Equals(s.Name, Name, StringComparison.Ordinal),
            "Entity", Name);
    }

    internal override string GetDescription() => $"RemoveStage({EntityName}.{Name})";
}

public sealed record AddActionChange(
    string EntityName,
    string Name,
    Visibility Visibility = Visibility.Private
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var visibility = Visibility;
        context.AppendChildToEntity(EntityName, e => e.Actions,
                (e, actions) => e with { Actions = actions },
                new Action(Name, InvocationResult.Void, [], [], []) { Visibility = visibility },
            $"Entity '{EntityName}' not found — cannot add action '{Name}'");
        PromoteSameNamedStageActions(context, visibility);
    }

    /// <summary>
    /// A stage shell can be declared before the entity-level action it mirrors.
    /// <see cref="AddActionToStageChange"/> copies only an entity action that already
    /// exists at apply time, so promote a shell already in place to the same
    /// max(source, shell) the forward declaration order produces. Declaration order
    /// then never changes the resulting mark.
    /// </summary>
    private void PromoteSameNamedStageActions(DomainMutationContext context, Visibility visibility) {
        var entity = context.FindEntity(EntityName);
        if (entity is null
            || !entity.Stages.Any(s => s.Actions.Any(a => string.Equals(a.Name, Name, StringComparison.Ordinal))))
            return;

        context.UpdateEntity(EntityName, e => e with {
            Stages = e.Stages.Select(s => s.Actions.Any(a => string.Equals(a.Name, Name, StringComparison.Ordinal))
                ? s with {
                    Id = s.Id,
                    Actions = s.Actions.Select(a =>
                        string.Equals(a.Name, Name, StringComparison.Ordinal) && visibility > a.Visibility
                            ? a with { Id = a.Id, Visibility = visibility }
                            : a).ToList()
                }
                : s).ToList()
        }, $"Entity '{EntityName}' not found — cannot promote action '{Name}'");
    }

    internal override string GetDescription() => $"Add Action '{Name}' to Entity '{EntityName}'";
}

public sealed record RemoveActionChange(
    string EntityName,
    string Name
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        RemoveFromEntity(context, EntityName,
            e => e.Actions,
            (e, actions) => e with { Actions = actions },
            a => string.Equals(a.Name, Name, StringComparison.Ordinal),
            "Entity", Name);
    }

    internal override string GetDescription() => $"RemoveAction({EntityName}.{Name})";
}

/// <summary>
/// Attaches an Effect (Create, Publish, StageTransition, etc.) to an existing Action on an Entity.
/// </summary>
public sealed record AddEffectToActionChange(
    string EntityName,
    string ActionName,
    Effect Effect,
    string? StageName = null
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.AppendChildToAction(EntityName, ActionName, a => a.Effects,
            (a, effects) => a with { Effects = effects }, Effect,
            $"Action '{ActionName}' on Entity '{EntityName}' not found — cannot add effect",
            searchStages: true, stageName: StageName);
    }

    internal override string GetDescription() => $"Add effect to Action '{ActionName}' on Entity '{EntityName}'";
}

public sealed record AddPolicyToEntityChange(
    string EntityName,
    Policy Policy
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.AppendChildToEntity(EntityName, e => e.Policies,
                (e, policies) => e with { Policies = policies }, Policy,
            $"Entity '{EntityName}' not found — cannot add policy '{Policy.Name}'");
    }

    internal override string GetDescription() => $"AddPolicyToEntity({EntityName}.{Policy.Name})";
}

/// <summary>
/// Adds a Policy to a Stage on an Entity.
/// </summary>
public sealed record AddPolicyToStageChange(
    string EntityName,
    string StageName,
    Policy Policy
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.AppendChildToStage(EntityName, StageName, s => s.Policies,
                (s, policies) => s with { Policies = policies }, Policy,
            $"Stage '{StageName}' on Entity '{EntityName}' not found — cannot add policy '{Policy.Name}'");
    }

    internal override string GetDescription() => $"Add Policy '{Policy.Name}' to Stage '{StageName}' on Entity '{EntityName}'";
}

public sealed record AddPolicyToActionChange(
    string EntityName,
    string ActionName,
    Policy Policy,
    string? StageName = null
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        if (StageName is null) {
            var actionStatus = context.ResolveAction(EntityName, ActionName, searchStages: true, out _);
            if (actionStatus == DomainMutationContext.ResolveStatus.AmbiguousAction) {
                context.Errors.Add(
                    $"Action '{ActionName}' on Entity '{EntityName}' is ambiguous — cannot add policy '{Policy.Name}'.");
                return;
            }
        }

        context.UpdateAction(EntityName, ActionName, a => a with {
            Policies = a.Policies.Append(Policy).ToList()
        },
            $"Action '{ActionName}' on Entity '{EntityName}' not found — cannot add policy '{Policy.Name}'",
            searchStages: true, stageName: StageName);
    }

    internal override string GetDescription() => $"Add Policy '{Policy.Name}' to Action '{ActionName}' on Entity '{EntityName}'";
}

public sealed record RemovePolicyFromEntityChange(
    string EntityName,
    string PolicyName
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        RemoveFromEntity(context, EntityName,
            e => e.Policies,
            (e, policies) => e with { Policies = policies },
            p => string.Equals(p.Name, PolicyName, StringComparison.Ordinal),
            "Entity", PolicyName);
    }

    internal override string GetDescription() => $"RemovePolicyFromEntity({EntityName}.{PolicyName})";
}

/// <summary>
/// Removes a Policy from a Stage on an Entity.
/// </summary>
public sealed record RemovePolicyFromStageChange(
    string EntityName,
    string StageName,
    string PolicyName
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var stageStatus = context.ResolveStage(EntityName, StageName, out var stage);
        if (stageStatus == DomainMutationContext.ResolveStatus.AmbiguousStage) {
            context.Errors.Add(
                $"Stage '{StageName}' on Entity '{EntityName}' is ambiguous — cannot remove policy '{PolicyName}'.");
            return;
        }

        if (stageStatus == DomainMutationContext.ResolveStatus.Found
            && stage is not null
            && !stage.Policies.Any(p => string.Equals(p.Name, PolicyName, StringComparison.Ordinal))) {
            context.RequireTarget(false,
                $"Policy '{PolicyName}' not found on Stage '{StageName}' of Entity '{EntityName}' — nothing to remove");
            return;
        }

        context.UpdateStage(EntityName, StageName, s => s with {
            Policies = s.Policies.Where(p => !string.Equals(p.Name, PolicyName, StringComparison.Ordinal)).ToList()
        },
            $"Stage '{StageName}' on Entity '{EntityName}' not found — cannot remove policy '{PolicyName}'");
    }

    internal override string GetDescription() => $"RemovePolicyFromStage({EntityName}.{StageName}.{PolicyName})";
}

public sealed record RemovePolicyFromActionChange(
    string EntityName,
    string ActionName,
    string PolicyName
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var actionStatus = context.ResolveAction(EntityName, ActionName, searchStages: true, out var action);
        if (actionStatus == DomainMutationContext.ResolveStatus.AmbiguousAction) {
            context.Errors.Add(
                $"Action '{ActionName}' on Entity '{EntityName}' is ambiguous — cannot remove policy '{PolicyName}'.");
            return;
        }

        if (actionStatus == DomainMutationContext.ResolveStatus.Found
            && action is not null
            && !action.Policies.Any(p => string.Equals(p.Name, PolicyName, StringComparison.Ordinal))) {
            context.RequireTarget(false,
                $"Policy '{PolicyName}' not found on Action '{ActionName}' of Entity '{EntityName}' — nothing to remove");
            return;
        }

        context.UpdateAction(EntityName, ActionName, a => a with {
            Policies = a.Policies.Where(p => !string.Equals(p.Name, PolicyName, StringComparison.Ordinal)).ToList()
        },
            $"Action '{ActionName}' on Entity '{EntityName}' not found — cannot remove policy '{PolicyName}'",
            searchStages: true);
    }

    internal override string GetDescription() => $"Remove Policy '{PolicyName}' from Action '{ActionName}' on Entity '{EntityName}'";
}

public sealed record AddParameterToActionChange(
    string EntityName,
    string ActionName,
    Property Parameter,
    string? StageName = null
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.AppendChildToAction(EntityName, ActionName, a => a.Parameters,
            (a, parameters) => a with { Parameters = parameters }, Parameter,
            $"Action '{ActionName}' on Entity '{EntityName}' not found — cannot add parameter '{Parameter.Name}'",
            searchStages: true, stageName: StageName);
    }

    internal override string GetDescription() => $"Add parameter '{Parameter.Name}' to Action '{ActionName}' on Entity '{EntityName}'";
}

public sealed record AddOnEntryEffectToStageChange(
    string EntityName,
    string StageName,
    Effect Effect
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.AppendChildToStage(EntityName, StageName, s => s.OnEntryEffects,
                (s, effects) => s with { OnEntryEffects = effects }, Effect,
            $"Stage '{StageName}' on Entity '{EntityName}' not found — cannot add OnEntry effect");
    }

    internal override string GetDescription() => $"Add OnEntry effect to Stage '{StageName}' on Entity '{EntityName}'";
}

public sealed record AddOnExitEffectToStageChange(
    string EntityName,
    string StageName,
    Effect Effect
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.AppendChildToStage(EntityName, StageName, s => s.OnExitEffects,
                (s, effects) => s with { OnExitEffects = effects }, Effect,
            $"Stage '{StageName}' on Entity '{EntityName}' not found — cannot add OnExit effect");
    }

    internal override string GetDescription() => $"AddOnExitEffectToStage({EntityName}.{StageName})";
}

public sealed record AddRelationshipChange(
    string Name,
    DomainTypeReference Source,
    DomainTypeReference Target,
    RelationshipCardinality Cardinality,
    IReadOnlyList<Property> Properties,
    bool SourceOwnsTarget = false,
    string? Inverse = null,
    bool IsOptional = false
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var newRel = new Relationship(Name, Source, Target, Cardinality, Properties) {
            SourceOwnsTarget = SourceOwnsTarget,
            Inverse = Inverse,
            IsOptional = IsOptional
        };
        context.ReplaceInEntity(Source.TypeName,
            _ => true,
            e => e with { Navigations = [.. e.Navigations, newRel] },
            $"Relationship '{Name}' cannot be added — source entity '{Source.TypeName}' not found");
        context.ModifiedNodes.Add(newRel);
    }

    internal override string GetDescription() => $"AddRelationship({Name})";
}

public sealed record RemoveRelationshipChange(
    string SourceEntityName,
    string Name
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.ReplaceInEntity(SourceEntityName,
            e => e.Navigations.Any(r => string.Equals(r.Name, Name, StringComparison.Ordinal)),
            e => e with {
                Navigations = e.Navigations.Where(r => !string.Equals(r.Name, Name, StringComparison.Ordinal)).ToList()
            },
            $"Relationship '{Name}' on entity '{SourceEntityName}' not found — nothing to remove");
    }

    internal override string GetDescription() => $"RemoveRelationship({SourceEntityName}.{Name})";
}

public sealed record RemoveParameterFromActionChange(
    string EntityName,
    string ActionName,
    string ParameterName
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateAction(EntityName, ActionName, a => a with {
            Parameters = a.Parameters.Where(p => !string.Equals(p.Name, ParameterName, StringComparison.Ordinal)).ToList()
        },
            $"Action '{ActionName}' on Entity '{EntityName}' not found — cannot remove parameter '{ParameterName}'",
            searchStages: true);
    }

    internal override string GetDescription() => $"Remove parameter '{ParameterName}' from Action '{ActionName}' on Entity '{EntityName}'";
}

public sealed record RemoveEffectFromActionChange(
    string EntityName,
    string ActionName,
    Effect EffectToRemove
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateAction(EntityName, ActionName, a => a with {
            Effects = a.Effects.Where(eff => !ReferenceEquals(eff, EffectToRemove)).ToList()
        },
            $"Action '{ActionName}' on Entity '{EntityName}' not found — cannot remove effect",
            searchStages: true);
    }

    internal override string GetDescription() => $"Remove effect from Action '{ActionName}' on Entity '{EntityName}'";
}

public sealed record RemoveOnEntryEffectFromStageChange(
    string EntityName,
    string StageName,
    Effect EffectToRemove
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateStage(EntityName, StageName, s => s with {
            OnEntryEffects = s.OnEntryEffects.Where(eff => !ReferenceEquals(eff, EffectToRemove)).ToList()
        },
            $"Stage '{StageName}' on Entity '{EntityName}' not found — cannot remove OnEntry effect");
    }

    internal override string GetDescription() => $"RemoveOnEntryEffectFromStage({EntityName}.{StageName})";
}

public sealed record RemoveOnExitEffectFromStageChange(
    string EntityName,
    string StageName,
    Effect EffectToRemove
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateStage(EntityName, StageName, s => s with {
            OnExitEffects = s.OnExitEffects.Where(eff => !ReferenceEquals(eff, EffectToRemove)).ToList()
        },
            $"Stage '{StageName}' on Entity '{EntityName}' not found — cannot remove OnExit effect");
    }

    internal override string GetDescription() => $"RemoveOnExitEffectFromStage({EntityName}.{StageName})";
}

public sealed record SetActionResultChange(
    string EntityName,
    string ActionName,
    InvocationResult Result,
    string? StageName = null
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateAction(EntityName, ActionName, a => a with { Result = Result },
            $"Action '{ActionName}' on Entity '{EntityName}' not found — cannot set result",
            searchStages: true, stageName: StageName);
    }

    internal override string GetDescription() => $"Set result for Action '{ActionName}' on Entity '{EntityName}'";
}

public sealed record SetActionRouteChange(
    string EntityName,
    string ActionName,
    ActionRoute Route,
    string? StageName = null
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateAction(EntityName, ActionName, a => a with { Route = Route },
            $"Action '{ActionName}' on Entity '{EntityName}' not found — cannot set route",
            searchStages: true, stageName: StageName);
    }

    internal override string GetDescription() => $"Set route for Action '{ActionName}' on Entity '{EntityName}'";
}

public sealed record AddValueTypeChange(
    string Name,
    IReadOnlyList<Property> Properties,
    Visibility Visibility = Visibility.Private
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        TermFacetGuard.ValidateFacets(Properties.SelectMany(p => p.Facets));
        var newValueType = new ValueType(Name, Properties, []) { Visibility = Visibility };
        context.Types.Add(newValueType);
        context.ModifiedNodes.Add(newValueType);
    }

    internal override string GetDescription() => $"AddValueType({Name})";
}

/// <summary>Adds a top-level named constrained scalar type.</summary>
public sealed record AddNamedConstrainedTypeChange(
    string Name,
    DomainTypeReference BaseType,
    IReadOnlyList<Constraint> Constraints,
    Visibility Visibility = Visibility.Private
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var newType = new NamedConstrainedType(Name, BaseType, Constraints, Visibility);
        AddToTypes(context, newType);
    }

    internal override string GetDescription() => $"Add named type '{Name}'";
}

public sealed record RemoveValueTypeChange(
    string Name
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        RemoveAllWithGuard(context, context.Types,
            t => t is ValueType v && string.Equals(v.Name, Name, StringComparison.Ordinal),
            $"ValueType '{Name}' not found — nothing to remove");
    }

    internal override string GetDescription() => $"RemoveValueType({Name})";
}

/// <summary>
/// Adds a PrimitiveType to the domain.
/// </summary>
public sealed record AddPrimitiveTypeChange(
    string Name,
    PrimitiveSemantics Semantics,
    IReadOnlyList<Constraint> Constraints
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var newPrimitive = new PrimitiveType(Name, Semantics, Constraints);
        context.Types.Add(newPrimitive);
        context.ModifiedNodes.Add(newPrimitive);
    }

    internal override string GetDescription() => $"Add PrimitiveType '{Name}' ({Semantics})";
}

public sealed record RemovePrimitiveTypeChange(
    string Name
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        RemoveAllWithGuard(context, context.Types,
            t => t is PrimitiveType p && string.Equals(p.Name, Name, StringComparison.Ordinal),
            $"PrimitiveType '{Name}' not found — nothing to remove");
    }

    internal override string GetDescription() => $"Remove PrimitiveType '{Name}'";
}

public sealed record AddActionToStageChange(
    string EntityName,
    string StageName,
    string Name,
    Visibility visibility = Visibility.Private
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        // SA: Look for an entity-level action with the same name. If found,
        // copy its effects, policies, parameters, and result type so the
        // stage-scoped action is not an empty shell. This prevents the silent
        // no-op that occurs when AddActionToStage creates an empty copy while
        // effects were added to the entity-level action only.
        // See Phase 3 §6e (Stage-Action Semantics).
        var actionStatus = context.ResolveAction(EntityName, Name, searchStages: false, out var source);
        if (actionStatus == DomainMutationContext.ResolveStatus.AmbiguousAction) {
            context.Errors.Add(
                $"Action '{Name}' on Entity '{EntityName}' is ambiguous — cannot add action to stage '{StageName}'.");
            return;
        }

        context.UpdateStage(EntityName, StageName, s => s with {
            Actions = s.Actions.Append(
                    source is not null
                        ? new Action(Name, source.Result, source.Parameters.ToArray(),
                            source.Effects.ToArray(), source.Policies.ToArray()) {
                            Visibility = source.Visibility > visibility ? source.Visibility : visibility
                        }
                        : new Action(Name, InvocationResult.Void, [], [], []) { Visibility = visibility }
                ).ToList()
        },
            $"Stage '{StageName}' on Entity '{EntityName}' not found — cannot add action '{Name}'");
    }

    internal override string GetDescription() => $"Add Action '{Name}' to Stage '{StageName}' on Entity '{EntityName}'";
}

public sealed record RemoveActionFromStageChange(
    string EntityName,
    string StageName,
    string Name
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var stageStatus = context.ResolveStage(EntityName, StageName, out var stage);
        if (stageStatus == DomainMutationContext.ResolveStatus.AmbiguousStage) {
            context.Errors.Add(
                $"Stage '{StageName}' on Entity '{EntityName}' is ambiguous — cannot remove action '{Name}'.");
            return;
        }

        if (stageStatus == DomainMutationContext.ResolveStatus.Found
            && stage is not null
            && !stage.Actions.Any(a => string.Equals(a.Name, Name, StringComparison.Ordinal))) {
            context.RequireTarget(false,
                $"Action '{Name}' not found on Stage '{StageName}' of Entity '{EntityName}' — nothing to remove");
            return;
        }

        context.UpdateStage(EntityName, StageName, s => s with {
            Actions = s.Actions.Where(a => !string.Equals(a.Name, Name, StringComparison.Ordinal)).ToList()
        },
            $"Stage '{StageName}' on Entity '{EntityName}' not found — cannot remove action '{Name}'");
    }

    internal override string GetDescription() => $"Remove Action '{Name}' from Stage '{StageName}' on Entity '{EntityName}'";
}

/// <summary>
/// Sets the name of the Domain.
/// </summary>
public sealed record SetDomainNameChange(
    string Name
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.DomainName = Name;
        // Domain root itself is not in ModifiedNodes (the root is replaced by ToDomain)
    }

    internal override string GetDescription() => $"Set domain name to '{Name}'";
}

/// <summary>
/// Adds one extension id to the domain (additive). Duplicate id fails closed.
/// When a session is passed to <see cref="DomainEvolution.Apply"/> or
/// <see cref="DomainEvolution.ApplyAndAnalyze"/>, an id that session has not loaded throws there.
/// </summary>
public sealed record AddDomainLibraryChange(
    string ExtensionId
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        ArgumentException.ThrowIfNullOrWhiteSpace(ExtensionId);
        if (context.Extensions.Any(id => string.Equals(id, ExtensionId, StringComparison.Ordinal))) {
            context.Errors.Add($"Domain already depends on extension '{ExtensionId}'.");
            return;
        }
        context.Extensions.Add(ExtensionId);
        foreach (var (name, semantics) in context.ExtensionPrimitiveSeeds(ExtensionId)) {
            if (context.Types.Any(t => t is PrimitiveType p
                && string.Equals(p.Name, name, StringComparison.Ordinal)))
                continue;
            new AddPrimitiveTypeChange(name, semantics, []).ApplyTo(context);
        }
    }

    internal override string GetDescription() => $"Add domain extension '{ExtensionId}'";
}

/// <summary>
/// Adds a Property to a Relationship.
/// </summary>
public sealed record AddPropertyToRelationshipChange(
    string SourceEntityName,
    string RelationshipName,
    Property Property
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateRelationship(SourceEntityName, RelationshipName, r => r with {
            Properties = r.Properties.Append(Property).ToList()
        },
            $"Relationship '{RelationshipName}' on entity '{SourceEntityName}' not found — cannot add property '{Property.Name}'");
    }

    internal override string GetDescription() => $"Add property '{Property.Name}' to Relationship '{SourceEntityName}.{RelationshipName}'";
}

public sealed record RemovePropertyFromRelationshipChange(
    string SourceEntityName,
    string RelationshipName,
    string PropertyName
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var rel = context.FindRelationship(SourceEntityName, RelationshipName);
        if (rel is not null && !rel.Properties.Any(p => string.Equals(p.Name, PropertyName, StringComparison.Ordinal))) {
            context.RequireTarget(false,
                $"Property '{PropertyName}' not found on Relationship '{RelationshipName}' — nothing to remove");
            return;
        }
        context.UpdateRelationship(SourceEntityName, RelationshipName, r => r with {
            Properties = r.Properties.Where(p => !string.Equals(p.Name, PropertyName, StringComparison.Ordinal)).ToList()
        },
            $"Relationship '{RelationshipName}' on entity '{SourceEntityName}' not found — cannot remove property '{PropertyName}'");
    }

    internal override string GetDescription() => $"Remove property '{PropertyName}' from Relationship '{SourceEntityName}.{RelationshipName}'";
}

/// <summary>
/// Adds a Constraint to an Entity's Property by name. Adding a constraint the property
/// already carries identically is a no-op: the property stays canonical, so a later Lower
/// does not compile the same guard twice.
/// </summary>
public sealed record AddConstraintToPropertyChange(
    string EntityName,
    string PropertyName,
    Constraint Constraint
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateProperty(EntityName, PropertyName, p => {
                var local = p.DeclaredConstraints ?? p.Constraints;
                if (local.Any(existing => ConstraintMerge.Identical(existing, Constraint)))
                    return p;
                var next = local.Append(Constraint).ToList();
                return p.DeclaredConstraints is not null
                    ? p with { DeclaredConstraints = next }
                    : p with { Constraints = next };
            },
            $"Property '{PropertyName}' on Entity '{EntityName}' not found — cannot add constraint");
    }

    internal override string GetDescription() => $"Add constraint {Constraint.GetType().Name} to property '{PropertyName}' on Entity '{EntityName}'";
}

public sealed record RemoveConstraintFromPropertyChange(
    string EntityName,
    string PropertyName,
    Constraint Constraint
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateProperty(EntityName, PropertyName, p => {
                if (p.DeclaredConstraints is not null)
                    return p with {
                        DeclaredConstraints = p.DeclaredConstraints
                            .Where(c => !ReferenceEquals(c, Constraint) && !ConstraintMerge.Identical(c, Constraint))
                            .ToList()
                    };
                return p with {
                    Constraints = p.Constraints
                        .Where(c => !ReferenceEquals(c, Constraint) && !ConstraintMerge.Identical(c, Constraint))
                        .ToList()
                };
            },
            $"Property '{PropertyName}' on Entity '{EntityName}' not found — cannot remove constraint");
    }

    internal override string GetDescription() => $"Remove constraint from property '{PropertyName}' on Entity '{EntityName}'";
}

/// <summary>
/// Adds a Constraint to a DomainType (Entity, ValueType, PrimitiveType).
/// </summary>
public sealed record AddConstraintToDomainTypeChange(
    string TypeName,
    Constraint Constraint
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateType(TypeName, t => t with { Constraints = t.Constraints.Append(Constraint).ToList() },
            $"Type '{TypeName}' not found — cannot add constraint");
    }

    internal override string GetDescription() => $"Add constraint {Constraint.GetType().Name} to type '{TypeName}'";
}

public sealed record RemoveConstraintFromDomainTypeChange(
    string TypeName,
    Constraint Constraint
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateType(TypeName, t => t with {
            Constraints = t.Constraints.Where(c => !ReferenceEquals(c, Constraint)).ToList()
        },
            $"Type '{TypeName}' not found — cannot remove constraint");
    }

    internal override string GetDescription() => $"Remove constraint from type '{TypeName}'";
}

/// <summary>
/// Adds a Facet to an Entity's (or other DomainType's) Properties by name.
/// </summary>
public sealed record AddFacetToPropertyChange(
    string EntityName,
    string PropertyName,
    Facet Facet
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        TermFacetGuard.Validate(Facet);
        context.UpdateProperty(EntityName, PropertyName, p => p with {
            Facets = p.Facets.Append(Facet).ToList()
        },
            $"Property '{PropertyName}' on Entity '{EntityName}' not found — cannot add facet");
    }

    internal override string GetDescription() => $"Add facet {Facet.GetType().Name} to property '{PropertyName}' on Entity '{EntityName}'";
}

/// <summary>
/// Adds a Facet to a DomainType (Entity, ValueType, PrimitiveType, EnumType).
/// </summary>
public sealed record AddFacetToDomainTypeChange(
    string TypeName,
    Facet Facet
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        TermFacetGuard.Validate(Facet);
        context.UpdateType(TypeName, t => t with { Facets = t.Facets.Append(Facet).ToList() },
            $"Type '{TypeName}' not found — cannot add facet");
    }

    internal override string GetDescription() => $"Add facet {Facet.GetType().Name} to type '{TypeName}'";
}

public sealed record ChangePropertyTypeChange(
    string EntityName,
    string PropertyName,
    DomainTypeReference NewType
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateProperty(EntityName, PropertyName, p => p with {
                Type = NewType,
                Constraints = p.DeclaredConstraints ?? p.Constraints,
                DeclaredConstraints = null
            },
            $"Property '{PropertyName}' on Entity '{EntityName}' not found — cannot change type");
    }

    internal override string GetDescription() => $"Change property '{PropertyName}' type on Entity '{EntityName}'";
}

public sealed record SetRelationshipShapeChange(
    string SourceEntityName,
    string RelationshipName,
    DomainTypeReference? NewSource = null,
    DomainTypeReference? NewTarget = null,
    RelationshipCardinality? NewCardinality = null,
    bool? NewSourceOwnsTarget = null,
    bool? NewIsOptional = null
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateRelationship(SourceEntityName, RelationshipName, r => r with {
            Source = NewSource ?? r.Source,
            Target = NewTarget ?? r.Target,
            Cardinality = NewCardinality ?? r.Cardinality,
            SourceOwnsTarget = NewSourceOwnsTarget ?? r.SourceOwnsTarget,
            IsOptional = NewIsOptional ?? r.IsOptional
        },
            $"Relationship '{RelationshipName}' on entity '{SourceEntityName}' not found — cannot update shape");
    }

    internal override string GetDescription() => $"Update relationship shape for '{SourceEntityName}.{RelationshipName}'";
}

/// <summary>
/// Changes the semantics of a PrimitiveType.
/// </summary>
public sealed record SetPrimitiveSemanticsChange(
    string TypeName,
    PrimitiveSemantics NewSemantics
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateType(TypeName, t => t is PrimitiveType pt
                ? pt with { Semantics = NewSemantics }
                : t,
            $"Type '{TypeName}' not found — cannot set semantics");
    }

    internal override string GetDescription() => $"Set primitive type '{TypeName}' semantics to {NewSemantics}";
}

public sealed record AddStageToRelationshipChange(
    string SourceEntityName,
    string RelationshipName,
    Stage Stage
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.UpdateRelationship(SourceEntityName, RelationshipName, r => r with {
            Stages = r.Stages.Append(Stage).ToList()
        },
            $"Relationship '{RelationshipName}' on entity '{SourceEntityName}' not found — cannot add stage '{Stage.Name}'");
    }

    internal override string GetDescription() => $"Add stage '{Stage.Name}' to relationship '{SourceEntityName}.{RelationshipName}'";
}

public sealed record RemoveStageFromRelationshipChange(
    string SourceEntityName,
    string RelationshipName,
    string StageName
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var rel = context.FindRelationship(SourceEntityName, RelationshipName);
        if (rel is not null && !rel.Stages.Any(s => string.Equals(s.Name, StageName, StringComparison.Ordinal))) {
            context.RequireTarget(false,
                $"Stage '{StageName}' not found on Relationship '{RelationshipName}' — nothing to remove");
            return;
        }
        context.UpdateRelationship(SourceEntityName, RelationshipName, r => r with {
            Stages = r.Stages.Where(s => !string.Equals(s.Name, StageName, StringComparison.Ordinal)).ToList()
        },
            $"Relationship '{RelationshipName}' on entity '{SourceEntityName}' not found — cannot remove stage '{StageName}'");
    }

    internal override string GetDescription() => $"Remove stage '{StageName}' from relationship '{SourceEntityName}.{RelationshipName}'";
}

public sealed record AddPolicyToRelationshipChange(
    string SourceEntityName,
    string RelationshipName,
    Policy Policy
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.AddPolicyToRelationship(SourceEntityName, RelationshipName, Policy,
            $"Relationship '{RelationshipName}' on entity '{SourceEntityName}' not found — cannot add policy '{Policy.Name}'");
    }

    internal override string GetDescription() => $"Add policy '{Policy.Name}' to relationship '{SourceEntityName}.{RelationshipName}'";
}

// ── Enum type changes ─────────────────────────────────

public sealed record AddEnumTypeChange(
    string Name,
    IReadOnlyList<string> MemberNames,
    IReadOnlyDictionary<string, IReadOnlyList<Facet>>? MemberFacets = null,
    IReadOnlyList<Facet>? Facets = null
) : DomainChange {
    /// <summary>Export visibility carried onto the declared <see cref="EnumType"/>.</summary>
    public Visibility Visibility { get; init; } = Visibility.Private;

    internal override void ApplyTo(DomainMutationContext context) {
        TermFacetGuard.ValidateFacets(Facets);
        TermFacetGuard.ValidateMembers(Name, MemberNames, MemberFacets);
        context.Types.Add(new EnumType(Name, MemberNames, []) {
            Facets = Facets ?? [],
            MemberFacets = MemberFacets
                ?? new Dictionary<string, IReadOnlyList<Facet>>(StringComparer.Ordinal),
            Visibility = Visibility,
        });
        context.ModifiedNodes.Add(context.Types[^1]);
    }

    internal override string GetDescription() => $"Add enum type '{Name}' with {MemberNames.Count} members";
}

/// <summary>
/// Fail-closed guards for term metadata on the programmatic evolution surface. The DSL
/// parser validates too; a change constructed in code must not be able to persist a
/// malformed term or member facets for a member that does not exist.
/// </summary>
internal static class TermFacetGuard {
    public static void Validate(Facet facet) {
        if (facet is not Annotation annotation || !TermFacets.IsTermKeyword(annotation.Name))
            return;
        if (annotation.Name == TermFacets.Term)
            throw new InvalidOperationException("'term(...)' applies to enum members only.");
        ValidateShape(annotation);
    }

    /// <summary>
    /// Validates every term facet on one element: shape, one value per key, and
    /// <c>term</c> only where it has meaning (an enum member).
    /// </summary>
    public static void ValidateFacets(IEnumerable<Facet>? facets) {
        if (facets is null)
            return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var facet in facets) {
            if (facet is not Annotation annotation || !TermFacets.IsTermKeyword(annotation.Name))
                continue;
            if (annotation.Name == TermFacets.Term)
                throw new InvalidOperationException("'term(...)' applies to enum members only.");
            if (!seen.Add(annotation.Name))
                throw new InvalidOperationException(
                    $"Duplicate term annotation '{annotation.Name}(...)' on one element.");
            ValidateShape(annotation);
        }
    }

    public static void ValidateMembers(
        string enumName,
        IReadOnlyList<string> memberNames,
        IReadOnlyDictionary<string, IReadOnlyList<Facet>>? memberFacets) {
        if (memberFacets is null)
            return;
        foreach (var (member, facets) in memberFacets) {
            if (!memberNames.Contains(member, StringComparer.Ordinal))
                throw new InvalidOperationException(
                    $"Enum '{enumName}' has term metadata for '{member}', which is not a declared member.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var facet in facets) {
                if (facet is not Annotation annotation || !TermFacets.IsTermKeyword(annotation.Name))
                    continue;
                if (!seen.Add(annotation.Name))
                    throw new InvalidOperationException(
                        $"Duplicate term annotation '{annotation.Name}(...)' on enum member '{member}'.");
                ValidateShape(annotation);
            }
        }
    }

    private static void ValidateShape(Annotation annotation) {
        if (TermFacets.IsWellFormed(annotation.Name, annotation.Arguments))
            return;
        throw new InvalidOperationException(annotation.Name == TermFacets.Iri
            ? "Term annotation 'iri(...)' expects one absolute http(s) or urn IRI."
            : $"Term annotation '{annotation.Name}(...)' expects exactly one non-empty string argument.");
    }
}

public sealed record AddFunctionChange(
    string Name,
    IReadOnlyList<Property> Parameters,
    DomainTypeReference ReturnType,
    DomainExpression Body
) : DomainChange {
    public Visibility Visibility { get; init; } = Visibility.Private;

    internal override void ApplyTo(DomainMutationContext context) {
        var function = new DomainFunction(Name, Parameters, ReturnType, Body) { Visibility = Visibility };
        context.Functions.Add(function);
        context.ModifiedNodes.Add(function);
    }

    internal override string GetDescription() => $"Add function '{Name}'";
}

/// <summary>Adds a named read-only view declaration to the domain.</summary>
public sealed record AddViewChange(DomainView View) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        ArgumentNullException.ThrowIfNull(View);
        context.Views.Add(View);
    }

    internal override string GetDescription() => $"Add view '{View.Name}'";
}

/// <summary>Removes a named view declaration from the domain.</summary>
public sealed record RemoveViewChange(string Name) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        RemoveAllWithGuard(context, context.Views,
            view => string.Equals(view.Name, Name, StringComparison.Ordinal),
            $"View '{Name}' not found — nothing to remove");
    }

    internal override string GetDescription() => $"Remove view '{Name}'";
}

/// <summary>Adds a realtime hub declaration to the domain.</summary>
public sealed record AddHubChange(DomainHub Hub) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        ArgumentNullException.ThrowIfNull(Hub);
        context.Hubs.Add(Hub);
    }

    internal override string GetDescription() => $"Add hub '{Hub.Name}'";
}

/// <summary>Removes a realtime hub declaration from the domain.</summary>
public sealed record RemoveHubChange(string Name) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        RemoveAllWithGuard(context, context.Hubs,
            hub => string.Equals(hub.Name, Name, StringComparison.Ordinal),
            $"Hub '{Name}' not found — nothing to remove");
    }

    internal override string GetDescription() => $"Remove hub '{Name}'";
}

/// <summary>Adds an in-process port declaration to the domain.</summary>
public sealed record AddPortChange(DomainPort Port) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        ArgumentNullException.ThrowIfNull(Port);
        context.Ports.Add(Port);
    }

    internal override string GetDescription() => $"Add port '{Port.Name}'";
}

/// <summary>Removes an in-process port declaration by name.</summary>
public sealed record RemovePortChange(string Name) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        RemoveAllWithGuard(context, context.Ports,
            port => string.Equals(port.Name, Name, StringComparison.Ordinal),
            $"Port '{Name}' not found — nothing to remove");
    }

    internal override string GetDescription() => $"Remove port '{Name}'";
}

/// <summary>Adds a modeled seed block to the domain.</summary>
public sealed record AddSeedChange(DomainSeed Seed) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        ArgumentNullException.ThrowIfNull(Seed);
        context.Seeds.Add(Seed);
    }

    internal override string GetDescription() => $"Add seed '{Seed.Name}'";
}

/// <summary>Removes a modeled seed block by name.</summary>
public sealed record RemoveSeedChange(string Name) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        RemoveAllWithGuard(context, context.Seeds,
            seed => string.Equals(seed.Name, Name, StringComparison.Ordinal),
            $"Seed '{Name}' not found — nothing to remove");
    }

    internal override string GetDescription() => $"Remove seed '{Name}'";
}

/// <summary>Adds a failure-message catalog (#1982) to the domain.</summary>
public sealed record AddMessageCatalogChange(MessageCatalog Catalog) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        ArgumentNullException.ThrowIfNull(Catalog);
        context.MessageCatalogs.Add(Catalog);
    }

    internal override string GetDescription() => $"Add message catalog '{Catalog.Name}'";
}

public sealed record RemovePolicyFromRelationshipChange(
    string SourceEntityName,
    string RelationshipName,
    string PolicyName
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var rel = context.FindRelationship(SourceEntityName, RelationshipName);
        if (rel is not null && !rel.Policies.Any(p => string.Equals(p.Name, PolicyName, StringComparison.Ordinal))) {
            context.RequireTarget(false,
                $"Policy '{PolicyName}' not found on Relationship '{RelationshipName}' — nothing to remove");
            return;
        }
        context.RemovePolicyFromRelationship(SourceEntityName, RelationshipName, PolicyName,
            $"Relationship '{RelationshipName}' on entity '{SourceEntityName}' not found — cannot remove policy '{PolicyName}'");
    }

    internal override string GetDescription() => $"Remove policy '{PolicyName}' from relationship '{SourceEntityName}.{RelationshipName}'";
}

// --- Contract integration changes ---

public sealed record AddImportedContractChange(
    string Name,
    ContractSourceKind SourceKind,
    string SourceIdentifier,
    string Version
) : DomainChange {
    /// <summary>The <c>uses</c> id that seeded this contract; <c>null</c> for an authored block.</summary>
    public string? UsesId { get; init; }

    /// <summary>The surface version pinned on the seeding <c>uses</c> line, when one was written.</summary>
    public string? Pin { get; init; }

    /// <summary>Enums on the seeded surface. Carried so the seeded contract fingerprints the same surface the package exported.</summary>
    public IReadOnlyList<EnumType> Enums { get; init; } = [];

    /// <summary>Key-based reference schema for the public entities on the imported surface.</summary>
    public IReadOnlyList<ContractEntityKey> EntityKeys { get; init; } = [];

    /// <summary>Direct-call surface per public producer entity on the imported surface.</summary>
    public IReadOnlyList<ContractEntitySurface> EntitySurfaces { get; init; } = [];

    /// <summary>Public named constrained types on the seeded surface.</summary>
    public IReadOnlyList<ContractNamedType> NamedTypes { get; init; } = [];

    /// <summary>Producer storage vendor deployment fact carried from the seeded surface; not part of its fingerprint.</summary>
    public string? StoreVendor { get; init; }

    /// <summary>Public entity names on the seeded surface. Surface metadata only; never merged into the caller.</summary>
    public IReadOnlyList<string> Entities { get; init; } = [];

    internal override void ApplyTo(DomainMutationContext context) {
        var contract = new ImportedContract(Name, SourceKind, SourceIdentifier, Version, []) {
            UsesId = UsesId,
            Pin = Pin,
            Enums = Enums,
            Entities = Entities,
            EntityKeys = EntityKeys,
            EntitySurfaces = EntitySurfaces,
            NamedTypes = NamedTypes,
            StoreVendor = StoreVendor,
        };
        context.ImportedContracts.Add(contract);
        context.ModifiedNodes.Add(contract);
    }

    internal override string GetDescription() => $"Add imported contract '{Name}' ({SourceKind}:{SourceIdentifier} v{Version})";
}

public sealed record RemoveImportedContractChange(
    string Name
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var removed = context.ImportedContracts.RemoveAll(c =>
            string.Equals(c.Name, Name, StringComparison.Ordinal));
        if (removed == 0) {
            context.RequireTarget(false, $"Contract '{Name}' not found — nothing to remove");
            return;
        }
    }

    internal override string GetDescription() => $"Remove imported contract '{Name}'";
}

public sealed record AddContractEndpointChange(
    string ContractName,
    ContractEndpoint Endpoint
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var idx = context.ImportedContracts.FindIndex(c =>
            string.Equals(c.Name, ContractName, StringComparison.Ordinal));
        if (idx < 0) { context.RequireTarget(false, $"Contract '{ContractName}' not found — cannot add endpoint"); return; }
        var updated = context.ImportedContracts[idx] with {
            Id = context.ImportedContracts[idx].Id,
            Endpoints = context.ImportedContracts[idx].Endpoints.Append(Endpoint).ToList()
        };
        context.ImportedContracts[idx] = updated;
        context.ModifiedNodes.Add(updated);
    }

    internal override string GetDescription() => $"Add endpoint '{Endpoint.Name}' to contract '{ContractName}'";
}

public sealed record AddContractValueTypeChange(
    string ContractName,
    ValueType ValueType
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var idx = context.ImportedContracts.FindIndex(c =>
            string.Equals(c.Name, ContractName, StringComparison.Ordinal));
        if (idx < 0) {
            context.RequireTarget(false, $"Contract '{ContractName}' not found — cannot add value type '{ValueType.Name}'");
            return;
        }
        var updated = context.ImportedContracts[idx] with {
            Id = context.ImportedContracts[idx].Id,
            Types = context.ImportedContracts[idx].Types.Append(ValueType).ToList()
        };
        context.ImportedContracts[idx] = updated;
        context.ModifiedNodes.Add(updated);
        context.ModifiedNodes.Add(ValueType);
    }

    internal override string GetDescription() =>
        $"Add value type '{ValueType.Name}' to contract '{ContractName}'";
}

public sealed record RemoveContractEndpointChange(
    string ContractName,
    string EndpointName
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var idx = context.ImportedContracts.FindIndex(c =>
            string.Equals(c.Name, ContractName, StringComparison.Ordinal));
        if (idx < 0) {
            context.RequireTarget(false, $"Contract '{ContractName}' not found — cannot remove endpoint '{EndpointName}'");
            return;
        }
        if (!context.ImportedContracts[idx].Endpoints.Any(e =>
                string.Equals(e.Name, EndpointName, StringComparison.Ordinal))) {
            context.RequireTarget(false,
                $"Endpoint '{EndpointName}' not found on contract '{ContractName}' — nothing to remove");
            return;
        }
        var updated = context.ImportedContracts[idx] with {
            Id = context.ImportedContracts[idx].Id,
            Endpoints = context.ImportedContracts[idx].Endpoints
                .Where(e => !string.Equals(e.Name, EndpointName, StringComparison.Ordinal))
                .ToList()
        };
        context.ImportedContracts[idx] = updated;
        context.ModifiedNodes.Add(updated);
    }

    internal override string GetDescription() => $"Remove endpoint '{EndpointName}' from contract '{ContractName}'";
}

/// <summary>
/// Adds a <see cref="StageSubscription"/> to a stage on an entity.
/// </summary>
public sealed record AddStageSubscriptionChange(
    string EntityName,
    string StageName,
    StageSubscription Subscription
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.AppendChildToStage(EntityName, StageName, s => s.Subscriptions,
                (s, subs) => s with { Subscriptions = subs }, Subscription,
            $"Stage '{StageName}' on Entity '{EntityName}' not found — cannot add stage subscription");
    }

    internal override string GetDescription() =>
        $"Add stage subscription on '{RelationshipName(Subscription)}' to Stage '{StageName}' on Entity '{EntityName}'";

    private static string RelationshipName(StageSubscription sub) =>
        $"{sub.RelationshipName} -> {string.Join("/", sub.StageNames)} ({sub.Quantifier})";
}

/// <summary>
/// Removes a <see cref="StageSubscription"/> from a stage on an entity.
/// Matches by **semantic key** (RelationshipName, StageNames sequence, Quantifier)
/// rather than record identity, because <see cref="StageSubscription"/> inherits
/// <see cref="DomainObject"/> → <see cref="Node"/> so record equality includes <c>Node.Id</c>.
/// If multiple subscriptions match the same semantic key, all are removed.
/// </summary>
public sealed record RemoveStageSubscriptionChange(
    string EntityName,
    string StageName,
    StageSubscription SubscriptionToRemove
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        var stageStatus = context.ResolveStage(EntityName, StageName, out var stage);
        if (stageStatus == DomainMutationContext.ResolveStatus.AmbiguousStage) {
            context.Errors.Add(
                $"Stage '{StageName}' on Entity '{EntityName}' is ambiguous — cannot remove stage subscription '{SubscriptionKey(SubscriptionToRemove)}'.");
            return;
        }

        if (stageStatus == DomainMutationContext.ResolveStatus.Found
            && stage is not null
            && !stage.Subscriptions.Any(sub => SemanticMatch(sub, SubscriptionToRemove))) {
            context.RequireTarget(false,
                $"Stage subscription with key '{SubscriptionKey(SubscriptionToRemove)}' not found " +
                $"on Stage '{StageName}' of Entity '{EntityName}' — nothing to remove");
            return;
        }

        context.UpdateStage(EntityName, StageName, s => s with {
            Subscriptions = s.Subscriptions.Where(sub => !SemanticMatch(sub, SubscriptionToRemove)).ToList()
        },
            $"Stage '{StageName}' on Entity '{EntityName}' not found — cannot remove stage subscription");
    }

    internal override string GetDescription() =>
        $"Remove stage subscription '{SubscriptionKey(SubscriptionToRemove)}' from Stage '{StageName}' on Entity '{EntityName}'";

    private static string SubscriptionKey(StageSubscription sub) =>
        $"{sub.RelationshipName} -> {string.Join("/", sub.StageNames)} ({sub.Quantifier}" +
        (sub.PeerBinding is { Length: > 0 } ? $", as {sub.PeerBinding}" : "") + ")";

    private static bool SemanticMatch(StageSubscription a, StageSubscription b) {
        if (!string.Equals(a.RelationshipName, b.RelationshipName, StringComparison.Ordinal))
            return false;
        if (a.Quantifier != b.Quantifier)
            return false;
        if (!string.Equals(a.PeerBinding, b.PeerBinding, StringComparison.Ordinal))
            return false;
        if (a.StageNames.Count != b.StageNames.Count)
            return false;
        for (int i = 0; i < a.StageNames.Count; i++) {
            if (!string.Equals(a.StageNames[i], b.StageNames[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}

/// <summary>
/// Adds a <see cref="StageSubscription"/> to an entity (entity-level subscription).
/// Entity-level subscriptions fire regardless of the entity's current stage.
/// </summary>
public sealed record AddEntitySubscriptionChange(
    string EntityName,
    StageSubscription Subscription
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.AppendChildToEntity(EntityName, e => e.Subscriptions,
                (e, subs) => e with { Subscriptions = subs }, Subscription,
            $"Entity '{EntityName}' not found — cannot add entity subscription");
    }

    internal override string GetDescription() =>
        $"Add entity subscription '{Subscription.RelationshipName} -> {string.Join("/", Subscription.StageNames)}' to Entity '{EntityName}'";
}

/// <summary>
/// Sets an Entity's authored member order (S-15, Q12): every member the document declared, in
/// document order, as <c>(Kind, Name)</c> pairs. Names are not checked here — analysis owns
/// duplicate and reference rules — and the order is authoritative only when it covers every
/// member, because builder evolution can leave it partial.
/// </summary>
public sealed record SetEntityMemberOrderChange(
    string EntityName,
    IReadOnlyList<EntityMemberRef> MemberOrder
) : DomainChange {
    internal override void ApplyTo(DomainMutationContext context) {
        context.ReplaceInEntity(EntityName, _ => true, e => e with { MemberOrder = MemberOrder },
            $"Entity '{EntityName}' not found — cannot set member order");
    }

    internal override string GetDescription() =>
        $"Set member order ({MemberOrder.Count} members) on Entity '{EntityName}'";
}