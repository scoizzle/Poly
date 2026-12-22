using Poly.AbstractSyntax;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Evolution;

/// <summary>
/// Mutable snapshot of a <see cref="Domain"/> used during change application.
/// Collects errors when changes target missing entities, stages, or actions
/// — these are surfaced as structural failures in the evolution result.
/// <para>
/// <b>Resolve contract:</b> product evolution supplies
/// <see cref="MutationTargetIndexMetadata"/> from the catalog when the seed has
/// types; an empty seed has no targets and uses live lists. Stage/action
/// resolution is catalog-first; on index miss a single live-overlay scan of
/// the mutable entity in this context covers targets added earlier in the
/// same batch (prior analysis cannot know them). There is no ad-hoc multi-scan
/// beyond that overlay. Callers without an index use live entity lists only.
/// </para>
/// </summary>
internal sealed class DomainMutationContext {
    private readonly MutationTargetIndexMetadata? _mutationIndex;

    internal enum ResolveStatus {
        Found,
        MissingEntity,
        MissingStage,
        MissingAction,
        AmbiguousStage,
        AmbiguousAction
    }

    public string DomainName { get; set; }

    public List<DomainType> Types { get; }

    public List<ImportedContract> ImportedContracts { get; }

    public List<ContractBinding> ContractBindings { get; }

    public List<string> Extensions { get; }

    public List<DomainFunction> Functions { get; }

    /// <summary>The seed's not-understood ledger; metadata preserved across mutation.</summary>
    public NotUnderstoodLedger NotUnderstood { get; set; } = NotUnderstoodLedger.Empty;

    /// <summary>
    /// Nodes replaced or added during this mutation batch (Update* helpers and direct additions).
    /// </summary>
    public List<Node> ModifiedNodes { get; } = new();

    /// <summary>
    /// Errors collected during change application — e.g. targeting a missing entity, stage, or action.
    /// Checked after all changes are applied; any errors cause structural failure (rollback).
    /// </summary>
    public List<string> Errors { get; } = new();

    private readonly DomainSession? _session;
    private readonly LibraryCatalog _fallbackCatalog;

    /// <summary>
    /// The primitives an extension seeds. With a session, only what that session's library
    /// registered (none when it did not load the id; the session check reports that). Without
    /// one, the catalog of the session the domain is already bound to, else
    /// <see cref="LibraryCatalog.Core"/>.
    /// </summary>
    public IReadOnlyList<(string Name, PrimitiveSemantics Semantics)> ExtensionPrimitiveSeeds(string extensionId) {
        if (_session is not null) {
            if (!_session.Extensions.Contains(extensionId, StringComparer.Ordinal))
                return [];
            return _session.PrimitiveSeeds
                .Where(seed => string.Equals(seed.LibraryId, extensionId, StringComparison.Ordinal))
                .Select(seed => (seed.Name, seed.Semantics))
                .ToList();
        }
        return _fallbackCatalog.Contains(extensionId)
            ? _fallbackCatalog.Resolve(extensionId).PrimitiveSeeds
            : [];
    }

    public DomainMutationContext(
        Domain source, MutationTargetIndexMetadata? mutationIndex = null, DomainSession? session = null) {
        _session = session;
        _fallbackCatalog = RuntimeAnalysisCache.BoundSession(source)?.Options.Catalog ?? LibraryCatalog.Core;
        DomainName = source.Name;
        Types = new List<DomainType>(source.Types);
        ImportedContracts = new List<ImportedContract>(source.ImportedContracts);
        ContractBindings = new List<ContractBinding>(source.ContractBindings);
        Extensions = new List<string>(source.Extensions);
        Functions = new List<DomainFunction>(source.Functions);
        NotUnderstood = source.NotUnderstood;
        _mutationIndex = mutationIndex;
    }

    public Domain ToDomain() => new Domain(DomainName, Types) {
        ImportedContracts = ImportedContracts,
        ContractBindings = ContractBindings,
        Extensions = Extensions,
        Functions = Functions,
        NotUnderstood = NotUnderstood,
    };

    /// <summary>
    /// The next version of <paramref name="element"/>: whatever <paramref name="transform"/> changes, it is
    /// still the same domain element, so it keeps its <see cref="Node.Id"/> across the evolution.
    /// </summary>
    internal static T Evolve<T>(T element, Func<T, T> transform) where T : Node {
        var next = transform(element);
        return next.Id == element.Id ? next : (T)((Node)next with { Id = element.Id });
    }

    // --- Generic list helpers for ApplyTo methods ---

    /// <summary>
    /// Finds the first element in <paramref name="list"/> matching <paramref name="match"/>,
    /// applies <paramref name="transform"/>, replaces it in-place, and records it in <see cref="ModifiedNodes"/>.
    /// Records <paramref name="notFoundMessage"/> when no element matches.
    /// </summary>
    public void ReplaceInList<T>(
        List<T> list, Func<T, bool> match, Func<T, T> transform, string notFoundMessage) where T : Node {
        if (!TryReplaceInList(list, match, transform))
            Errors.Add(notFoundMessage);
    }

    private bool TryReplaceInList<T>(List<T> list, Func<T, bool> match, Func<T, T> transform) where T : Node {
        for (int i = 0; i < list.Count; i++) {
            if (match(list[i])) {
                var result = Evolve(list[i], transform);
                list[i] = result;
                ModifiedNodes.Add(result);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Finds an entity by name, checks <paramref name="hasTarget"/>, applies <paramref name="rebuildEntity"/>,
    /// and replaces the entity in-place. Records <paramref name="notFoundMessage"/> when the entity or
    /// <paramref name="hasTarget"/> is absent.
    /// </summary>
    public void ReplaceInEntity(
        string entityName, Func<Entity, bool> hasTarget, Func<Entity, Entity> rebuildEntity,
        string notFoundMessage) {
        if (!TryReplaceInEntity(entityName, hasTarget, rebuildEntity))
            Errors.Add(notFoundMessage);
    }

    private bool TryReplaceInEntity(
        string entityName, Func<Entity, bool> hasTarget, Func<Entity, Entity> rebuildEntity) {
        for (int i = 0; i < Types.Count; i++) {
            if (Types[i] is Entity e && string.Equals(e.Name, entityName, StringComparison.Ordinal)) {
                if (!hasTarget(e)) return false;
                var result = Evolve(e, rebuildEntity);
                Types[i] = result;
                ModifiedNodes.Add(result);
                return true;
            }
        }
        return false;
    }

    // --- Convenience wrappers (thin, tested) ---

    public void UpdateEntity(string name, Func<Entity, Entity> transform, string notFoundMessage) =>
        ReplaceInList(Types, t => t is Entity e && string.Equals(e.Name, name, StringComparison.Ordinal),
            t => transform((Entity)t), notFoundMessage);

    public void UpdateType(string name, Func<DomainType, DomainType> transform, string notFoundMessage) =>
        ReplaceInList(Types, t => string.Equals(t.Name, name, StringComparison.Ordinal),
            t => transform(t), notFoundMessage);

    public void UpdateRelationship(
        string sourceEntityName, string name, Func<Relationship, Relationship> transform, string notFoundMessage) =>
        ReplaceInEntity(sourceEntityName,
            e => e.Navigations.Any(r => string.Equals(r.Name, name, StringComparison.Ordinal)),
            e => e with {
                Navigations = e.Navigations.Select(r =>
                    string.Equals(r.Name, name, StringComparison.Ordinal) ? Evolve(r, transform) : r).ToList()
            }, notFoundMessage);

    public void UpdateImportedContract(
        string name, Func<ImportedContract, ImportedContract> transform, string notFoundMessage) =>
        ReplaceInList(ImportedContracts, c => string.Equals(c.Name, name, StringComparison.Ordinal),
            c => transform(c), notFoundMessage);

    public void UpdateContractBinding(
        string name, Func<ContractBinding, ContractBinding> transform, string notFoundMessage) =>
        ReplaceInList(ContractBindings, b => string.Equals(b.Name, name, StringComparison.Ordinal),
            b => transform(b), notFoundMessage);

    // ── Append-child helpers (coh-v1: dedupe near-identical Append shapes) ──

    /// <summary>
    /// Appends <paramref name="child"/> to an entity collection (e.g. Properties,
    /// Stages, Actions, Policies, Subscriptions) via the getter/rebuilder pair.
    /// Records <paramref name="notFoundMessage"/> when the entity is absent — same
    /// fail-closed contract as <see cref="UpdateEntity"/>.
    /// </summary>
    public void AppendChildToEntity<T>(
        string entityName,
        Func<Entity, IReadOnlyList<T>> getChildren,
        Func<Entity, IReadOnlyList<T>, Entity> rebuild,
        T child,
        string notFoundMessage) =>
        UpdateEntity(entityName, e => rebuild(e, getChildren(e).Append(child).ToList()), notFoundMessage);

    /// <summary>
    /// Appends <paramref name="child"/> to a stage collection (Policies, Effects,
    /// Subscriptions) on an entity. Same fail-loud contract as
    /// <see cref="UpdateStage"/>.
    /// </summary>
    public void AppendChildToStage<T>(
        string entityName,
        string stageName,
        Func<Stage, IReadOnlyList<T>> getChildren,
        Func<Stage, IReadOnlyList<T>, Stage> rebuild,
        T child,
        string notFoundMessage) =>
        UpdateStage(entityName, stageName, s => rebuild(s, getChildren(s).Append(child).ToList()), notFoundMessage);

    /// <summary>
    /// Appends <paramref name="child"/> to an action collection (Effects, Policies,
    /// Parameters). Same fail-loud contract as <see cref="UpdateAction"/>.
    /// </summary>
    public void AppendChildToAction<T>(
        string entityName,
        string actionName,
        Func<Action, IReadOnlyList<T>> getChildren,
        Func<Action, IReadOnlyList<T>, Action> rebuild,
        T child,
        string notFoundMessage,
        bool searchStages = false,
        string? stageName = null) =>
        UpdateAction(entityName, actionName,
            a => rebuild(a, getChildren(a).Append(child).ToList()), notFoundMessage, searchStages, stageName);

    public void UpdateAction(string entityName, string actionName, Func<Action, Action> transform,
        string notFoundMessage, bool searchStages = false, string? stageName = null) {
        if (stageName is not null) {
            ReplaceInEntity(entityName,
                e => e.Stages.Any(s =>
                    string.Equals(s.Name, stageName, StringComparison.Ordinal)
                    && s.Actions.Any(a => string.Equals(a.Name, actionName, StringComparison.Ordinal))),
                e => e with {
                    Stages = e.Stages.Select(s =>
                        string.Equals(s.Name, stageName, StringComparison.Ordinal)
                            ? s with {
                                Id = s.Id,
                                Actions = s.Actions.Select(a =>
                                    string.Equals(a.Name, actionName, StringComparison.Ordinal)
                                        ? Evolve(a, transform) : a).ToList()
                            }
                            : s).ToList()
                }, notFoundMessage);
            return;
        }

        // Try entity-level actions first
        if (TryReplaceInEntity(entityName,
                e => e.Actions.Any(a => string.Equals(a.Name, actionName, StringComparison.Ordinal)),
                e => e with {
                    Actions = e.Actions.Select(a =>
                    string.Equals(a.Name, actionName, StringComparison.Ordinal) ? Evolve(a, transform) : a).ToList()
                }))
            return;

        if (!searchStages) {
            Errors.Add(notFoundMessage);
            return;
        }

        // Fall back to stage-level actions. Without StageName this updates every
        // same-named action (legacy incremental API). Parser-authored stage
        // actions must pass StageName so a second Cancel does not append onto
        // the first stage's Cancel.
        ReplaceInEntity(entityName,
            e => e.Stages.Any(s => s.Actions.Any(a => string.Equals(a.Name, actionName, StringComparison.Ordinal))),
            e => e with {
                Stages = e.Stages.Select(s => s.Actions.Any(a =>
                string.Equals(a.Name, actionName, StringComparison.Ordinal))
                    ? s with {
                        Id = s.Id,
                        Actions = s.Actions.Select(a =>
                        string.Equals(a.Name, actionName, StringComparison.Ordinal) ? Evolve(a, transform) : a).ToList()
                    }
                    : s).ToList()
            }, notFoundMessage);
    }

    public void UpdateStage(
        string entityName, string stageName, Func<Stage, Stage> transform, string notFoundMessage) {
        var status = ResolveStage(entityName, stageName, out _);
        if (status is ResolveStatus.MissingEntity or ResolveStatus.MissingStage or ResolveStatus.AmbiguousStage) {
            Errors.Add(notFoundMessage);
            return;
        }

        ReplaceInEntity(entityName,
            e => e.Stages.Any(s => string.Equals(s.Name, stageName, StringComparison.Ordinal)),
            e => e with {
                Stages = e.Stages.Select(s =>
                string.Equals(s.Name, stageName, StringComparison.Ordinal) ? Evolve(s, transform) : s).ToList()
            }, notFoundMessage);
    }

    public void UpdateProperty(
        string entityName, string propertyName, Func<Property, Property> transform, string notFoundMessage) =>
        ReplaceInEntity(entityName,
            e => e.Properties.Any(p => string.Equals(p.Name, propertyName, StringComparison.Ordinal)),
            e => e with {
                Properties = e.Properties.Select(p =>
                string.Equals(p.Name, propertyName, StringComparison.Ordinal) ? Evolve(p, transform) : p).ToList()
            }, notFoundMessage);

    public void UpdateRelationshipStage(
        string sourceEntityName, string relationshipName, string stageName, Func<Stage, Stage> transform,
        string notFoundMessage) =>
        ReplaceInEntity(sourceEntityName,
            e => e.Navigations.Any(r =>
                string.Equals(r.Name, relationshipName, StringComparison.Ordinal)
                && r.Stages.Any(s => string.Equals(s.Name, stageName, StringComparison.Ordinal))),
            e => e with {
                Navigations = e.Navigations.Select(r =>
                    string.Equals(r.Name, relationshipName, StringComparison.Ordinal)
                        ? r with {
                            Id = r.Id,
                            Stages = r.Stages.Select(s =>
                            string.Equals(s.Name, stageName, StringComparison.Ordinal) ? Evolve(s, transform) : s).ToList()
                        }
                        : r).ToList()
            }, notFoundMessage);

    public void AddPolicyToRelationship(
        string sourceEntityName, string name, Policy policy, string notFoundMessage) =>
        ReplaceInEntity(sourceEntityName,
            e => e.Navigations.Any(r => string.Equals(r.Name, name, StringComparison.Ordinal)),
            e => e with {
                Navigations = e.Navigations.Select(r =>
                    string.Equals(r.Name, name, StringComparison.Ordinal)
                        ? r with { Id = r.Id, Policies = r.Policies.Append(policy).ToList() }
                        : r).ToList()
            }, notFoundMessage);

    public void RemovePolicyFromRelationship(
        string sourceEntityName, string name, string policyName, string notFoundMessage) =>
        ReplaceInEntity(sourceEntityName,
            e => e.Navigations.Any(r =>
                string.Equals(r.Name, name, StringComparison.Ordinal)
                && r.Policies.Any(p => string.Equals(p.Name, policyName, StringComparison.Ordinal))),
            e => e with {
                Navigations = e.Navigations.Select(r =>
                    string.Equals(r.Name, name, StringComparison.Ordinal)
                        ? r with { Id = r.Id, Policies = r.Policies.Where(p => !string.Equals(p.Name, policyName, StringComparison.Ordinal)).ToList() }
                        : r).ToList()
            }, notFoundMessage);

    public void AddType(DomainType type) {
        Types.Add(type);
        ModifiedNodes.Add(type);
    }

    public Entity? FindEntity(string name) =>
        (Entity?)Types.Find(t => t is Entity e && string.Equals(e.Name, name, StringComparison.Ordinal));

    public Relationship? FindRelationship(string sourceEntityName, string name) =>
        Types.OfType<Entity>()
            .Where(e => string.Equals(e.Name, sourceEntityName, StringComparison.Ordinal))
            .SelectMany(e => e.Navigations)
            .FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.Ordinal));

    public DomainType? FindType(string name) =>
        Types.Find(t => string.Equals(t.Name, name, StringComparison.Ordinal));

    public Action? FindActionOnAnyEntity(string actionName) {
        // Catalog-first when index present; live entity actions as overlay / no-index path.
        if (_mutationIndex is not null) {
            foreach (var kv in _mutationIndex.ActionsByEntity) {
                if (kv.Value.TryGetValue(actionName, out var matches) && matches.Count > 0)
                    return matches[0];
            }
        }

        for (int i = 0; i < Types.Count; i++) {
            if (Types[i] is Entity e) {
                var action = DomainAnalysis.FindAction(e, actionName);
                if (action is not null) return action;
            }
        }
        return null;
    }

    /// <summary>
    /// Resolves a stage by catalog index, then a single live-overlay of the
    /// mutable entity in this context (in-batch additions).
    /// </summary>
    public ResolveStatus ResolveStage(string entityName, string stageName, out Stage? stage) {
        stage = null;

        if (_mutationIndex is not null
            && _mutationIndex.EntitiesByName.ContainsKey(entityName)
            && _mutationIndex.StagesByEntity.TryGetValue(entityName, out var stagesByName)
            && stagesByName.TryGetValue(stageName, out var resolvedStage)) {
            stage = resolvedStage;
            return ResolveStatus.Found;
        }

        // Live overlay (in-batch) or sole path when no mutation index was supplied.
        var entity = FindEntity(entityName);
        if (entity is null)
            return ResolveStatus.MissingEntity;

        var matches = entity.Stages
            .Where(s => string.Equals(s.Name, stageName, StringComparison.Ordinal))
            .ToList();

        if (matches.Count == 0)
            return ResolveStatus.MissingStage;
        if (matches.Count > 1)
            return ResolveStatus.AmbiguousStage;

        stage = matches[0];
        return ResolveStatus.Found;
    }

    /// <summary>
    /// Resolves an action by catalog index, then a single live-overlay of the
    /// mutable entity in this context (in-batch additions).
    /// </summary>
    public ResolveStatus ResolveAction(
        string entityName,
        string actionName,
        bool searchStages,
        out Action? action) {
        action = null;

        if (_mutationIndex is not null
            && _mutationIndex.EntitiesByName.ContainsKey(entityName)
            && _mutationIndex.ActionsByEntity.TryGetValue(entityName, out var actionsByName)
            && actionsByName.TryGetValue(actionName, out var matches)
            && matches.Count > 0) {
            if (!searchStages) {
                var entityAction = matches.FirstOrDefault(candidate =>
                    _mutationIndex.EntitiesByName[entityName].Actions.Any(a => ReferenceEquals(a, candidate)));
                if (entityAction is null)
                    return ResolveStatus.MissingAction;
                action = entityAction;
                return ResolveStatus.Found;
            }

            if (matches.Count > 1)
                return ResolveStatus.AmbiguousAction;

            action = matches[0];
            return ResolveStatus.Found;
        }

        // Live overlay (in-batch) or sole path when no mutation index was supplied.
        var entity = FindEntity(entityName);
        if (entity is null)
            return ResolveStatus.MissingEntity;

        List<Action> actionMatches =
            entity.Actions.Where(a => string.Equals(a.Name, actionName, StringComparison.Ordinal)).ToList();

        if (searchStages) {
            actionMatches.AddRange(entity.Stages
                .SelectMany(s => s.Actions)
                .Where(a => string.Equals(a.Name, actionName, StringComparison.Ordinal)));
        }

        if (actionMatches.Count == 0)
            return ResolveStatus.MissingAction;
        if (actionMatches.Count > 1)
            return ResolveStatus.AmbiguousAction;

        action = actionMatches[0];
        return ResolveStatus.Found;
    }

    /// <summary>
    /// Records an error if <paramref name="targetExists"/> is false, indicating
    /// a remove-by-name found no matching child on an existing parent.
    /// </summary>
    public void RequireTarget(bool targetExists, string failureMessage) {
        if (!targetExists)
            Errors.Add(failureMessage);
    }
}