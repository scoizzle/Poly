using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;
using Poly.AbstractSyntax.Analysis;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Per-entity action metadata (parameters, return types, effective policies, stage transitions).
/// Published on the <see cref="Domain"/> node by <see cref="BehaviorPass"/>.
/// </summary>
public sealed record BehaviorMetadata(BehaviorModel Behavior) : IAnalysisMetadata {
    /// <summary>
    /// Adapter for callers that still read the model through this record: returns the
    /// <see cref="BehaviorModel"/> published by <see cref="BehaviorPass"/> and fails closed
    /// when the pass did not run.
    /// </summary>
    public static BehaviorModel From(Domain domain, AnalysisResult analysis) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);

        return analysis.GetMetadata<BehaviorMetadata>(domain)?.Behavior
            ?? throw new InvalidOperationException(
                $"Domain analysis for '{domain.Name}' did not produce {nameof(BehaviorMetadata)}. " +
                $"Run {nameof(BehaviorPass)} as part of the analysis pipeline.");
    }

    internal static BehaviorModel Build(Domain domain, INodeMetadataProvider metadata) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(metadata);

        var lookup = metadata.GetTypeLookup(domain)
            ?? throw new InvalidOperationException(
                $"BehaviorPass requires {nameof(DomainTypeLookupMetadata)} for domain '{domain.Name}' from {nameof(DomainCatalogPass)}.");
        var entities = lookup.Entities.ToList();
        var entityLookup = lookup.Types.Where(kvp => kvp.Value is Entity)
            .ToDictionary(kvp => kvp.Key, kvp => (Entity)kvp.Value, StringComparer.Ordinal);

        var behaviorEntities = new List<BehaviorEntity>();
        foreach (var entity in entities) {
            _ = metadata.GetStructure(entity)
                ?? throw new InvalidOperationException(
                    $"BehaviorPass requires {nameof(EntityStructureMetadata)} for entity '{entity.Name}' from {nameof(EntityStructureAnalyzer)}.");
            var actions = new List<BehaviorAction>();

            foreach (var action in entity.Actions)
                actions.Add(BuildAction(metadata, entity, action, entityLookup, stageName: null));
            foreach (var stage in entity.Stages)
                foreach (var action in stage.Actions)
                    actions.Add(BuildAction(metadata, entity, action, entityLookup, stage.Name));

            behaviorEntities.Add(new BehaviorEntity(entity.Name, actions));
        }

        return new BehaviorModel(domain.Name, behaviorEntities);
    }

    internal static BehaviorModel BuildBehavior(Domain domain) {
        var analysis = RuntimeAnalysisCache.Analysis(domain);
        return From(domain, analysis);
    }

    private static BehaviorAction BuildAction(
        INodeMetadataProvider metadata, Entity entity, Action action,
        Dictionary<string, Entity> entityLookup, string? stageName) {
        var isVoid = action.Result.Members.Count == 0;
        var resultTypeName = isVoid ? null : action.Result.Members[0].Type.TypeName;

        var capability = metadata.GetMetadata<ActionCapabilityMetadata>(action);
        var policies = capability?.View.EffectivePolicies
            .Where(p => !p.IsInlineGuard).Select(p => p.Name).ToList() ?? [];

        var parameters = action.Parameters.Select(p => {
            var isEntityRef = IsEntityRefParam(metadata, p, entityLookup);
            var isRequired = EntityStructureAnalyzer.IsRequired(p);
            return new BehaviorParameter(p.Name, p.Type.TypeName, isRequired, isEntityRef);
        }).ToList();

        var transitions = new List<StageTransitionTarget>();
        if (capability is not null) {
            foreach (var stage in capability.View.TransitionTargets)
                transitions.Add(new StageTransitionTarget(stage.Name));
        }

        return new BehaviorAction(entity.Name, stageName, action.Name, parameters, isVoid, resultTypeName, policies, transitions);
    }

    private static bool IsEntityRefParam(INodeMetadataProvider metadata, Property param, Dictionary<string, Entity> entityLookup) {
        var resolved = metadata.GetMetadata<ResolvedTypeReferenceMetadata>(param.Type);
        if (resolved is not null)
            return resolved.Type is Entity;
        return entityLookup.ContainsKey(param.Type.TypeName);
    }
}