using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Extensions.Storage;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (GuardSql) — the action handler loads the row once by route key and the entity
// method is the single state/collection guard evaluator, returning the exact typed failure. Only the
// leading parameter-only guards are evaluated in C# before the query so a bad payload never loses to
// a missing row; value-payload, required entry and entity-reference key guards keep that precedence.
public sealed partial class MinimalApiGenerator {
    private sealed record ActionGuardPlan(Action Definition, bool HasStageGate, ActionEntryPlan EntryPlan);

    private sealed record ResolvedAction(Action Definition, string? StageName, Stage? Stage, string? StageEnumTypeName) {
        public bool HasStageGate => StageName is not null && StageEnumTypeName is not null;
    }

    private ResolvedAction? ResolveActionDefinition(Entity entity, BehaviorAction action) {
        // Stage copies of one action name share a stage-dispatched method whose branches carry different
        // guards; lowering one branch's predicate would not match the row's branch. Only a unique action
        // definition (entity-level or one stage copy) has one guard prefix the handler can lower.
        var variants = new List<(Action Action, string? StageName)>();
        foreach (var candidate in entity.Actions)
            variants.Add((candidate, null));
        foreach (var stage in entity.Stages)
            foreach (var candidate in stage.Actions)
                variants.Add((candidate, stage.Name));
        var named = variants
            .Where(candidate => string.Equals(candidate.Action.Name, action.Name, StringComparison.Ordinal))
            .ToList();
        if (named.Count != 1)
            return null;
        var chosen = named[0];
        if (action.StageName is not null && !string.Equals(action.StageName, chosen.StageName, StringComparison.Ordinal))
            return null;
        var stageObject = chosen.StageName is null
            ? null
            : entity.Stages.FirstOrDefault(stage => string.Equals(stage.Name, chosen.StageName, StringComparison.Ordinal));
        var stageEnum = _entityStructureLookup.TryGetValue(entity.Name, out var structure)
            ? structure.StageEnumTypeName
            : GetStorageEntity(entity).StageEnumTypeName;
        return new ResolvedAction(chosen.Action, chosen.StageName, stageObject, stageEnum);
    }

    /// <summary>The unique action definition a handler can pre-validate, and whether a stage gate precedes its policies.</summary>
    private ActionGuardPlan? FindActionGuardPlan(Entity entity, BehaviorAction action) {
        if (ResolveActionDefinition(entity, action) is not { } resolved)
            return null;
        return new ActionGuardPlan(
            resolved.Definition, resolved.HasStageGate, _analysis.RequireActionEntryPlan(resolved.Definition));
    }

    private bool IsReadOnlyBehaviorAction(Entity entity, BehaviorAction action) {
        var definitions = entity.Actions
            .Concat(entity.Stages.SelectMany(stage => stage.Actions))
            .Where(candidate => string.Equals(candidate.Name, action.Name, StringComparison.Ordinal))
            .ToList();
        return definitions.Count > 0 && definitions.All(definition => IsReadOnlyEffects(entity, definition.Effects));
    }

    private bool IsReadOnlyEffects(Entity entity, IReadOnlyList<Effect> effects) =>
        effects.All(effect => IsReadOnlyEffect(entity, effect));

    private bool IsReadOnlyEffect(Entity entity, Effect effect) => effect switch {
        ConditionalEffect conditional => IsReadOnlyEffects(entity, conditional.ThenEffects)
            && IsReadOnlyEffects(entity, conditional.ElseEffects ?? []),
        CompositeEffect composite => IsReadOnlyEffects(entity, composite.Effects),
        ForEachEffect loop => IsReadOnlyEffects(entity, loop.Body),
        AssignEffect => false,
        CreateEntityInstance => false,
        CreateEntityInRelationshipEffect => false,
        LinkEffect => false,
        UnlinkEffect => false,
        StageTransitionEffect => false,
        InvokeActionEffect invoke when _analysis.GetMetadata<CrossDomainInvokeMetadata>(invoke) is { } cross =>
            cross.Action.IsReadOnly,
        InvokeActionEffect => false,
        ForEachInvokeEffect => false,
        _ => false,
    };

    private static string AllocateGuardItemName(ISet<string> usedNames) {
        var name = "guardItem";
        var suffix = 2;
        while (!usedNames.Add(name))
            name = "guardItem" + suffix++;
        return name;
    }
}
