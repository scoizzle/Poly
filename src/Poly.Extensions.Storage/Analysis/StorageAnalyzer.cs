using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.Extensions.Storage;

/// <summary>
/// Builds <see cref="StorageModel"/> — storage conventions applied to
/// shared domain facts (EntityStructureMetadata, AggregateModel).
///
/// Produces columns, navigations, foreign keys, soft-delete storage shape,
/// stage tracking storage shape, and subscription list backing fields.
///
/// P2: Accepts an optional <see cref="TypeMappingRegistry"/> for per-pack
/// type overrides and an optional <see cref="IStorageConvention"/> chain
/// for post-processing. When <c>column</c> / <c>table</c> annotations are
/// present on entity/property facets, they are applied to override the
/// baseline column name, column type, and entity table name.
/// </summary>
public sealed class StorageAnalyzer {
    /// <summary>
    /// Domain type name whose pack mapping answers for an enum column: the generated CLR
    /// enum is int-backed, so the column type is the pack's integer type.
    /// </summary>
    private const string EnumColumnBackingDomainType = "Int32";

    private readonly Domain _domain;
    private readonly List<Entity> _entities;
    private readonly List<Relationship> _relationships;
    private readonly Dictionary<string, Entity> _entityLookup;
    private readonly IReadOnlySet<string> _valueTypeNames;
    private readonly IReadOnlySet<string>? _enumTypeNames;
    private readonly AnalysisContext? _context;
    private readonly AnalysisResult? _analysis;
    private readonly TypeMappingRegistry _typeMaps;
    private readonly IReadOnlyList<IStorageConvention> _conventions;
    private readonly StorageDialect _dialect;

    private INodeMetadataProvider? EffectiveAnalysis => (INodeMetadataProvider?)_context ?? _analysis;

    private bool IsPipeline => _context is not null && _analysis is null;

    private EntityStructureMetadata? StructureOf(Entity entity) =>
        IsPipeline
            ? _context!.RequireMetadata<EntityStructureMetadata>(entity)
            : (_context?.GetStructure(entity) ?? _analysis?.GetStructure(entity));

    private NavigationPlanMetadata? NavigationPlan =>
        IsPipeline
            ? _context!.RequireModuleMetadata<NavigationPlanMetadata>()
            : (_context?.GetModuleMetadata<NavigationPlanMetadata>() ?? _analysis?.GetModuleMetadata<NavigationPlanMetadata>());

    private RelationshipContractMetadata? RelationshipContracts =>
        IsPipeline
            ? _context!.RequireModuleMetadata<RelationshipContractMetadata>()
            : (_context?.GetModuleMetadata<RelationshipContractMetadata>() ?? _analysis?.GetModuleMetadata<RelationshipContractMetadata>());

    private ActionInvariantMetadata? ActionInvariants(Poly.DomainModeling.Ontology.Action action) =>
        IsPipeline
            ? _context!.RequireMetadata<ActionInvariantMetadata>(action)
            : (_context?.GetMetadata<ActionInvariantMetadata>(action) ?? _analysis?.GetMetadata<ActionInvariantMetadata>(action));

    private IReadOnlyList<Property> EffectiveProperties(Entity entity) =>
        DirectRelationshipFacts.GetProperties(_domain, entity, EffectiveAnalysis);

    private bool TryGetEffectiveProperty(Entity entity, string name, out Property property) =>
        DirectRelationshipFacts.TryGetProperty(_domain, entity, name, EffectiveAnalysis, out property);

    public StorageAnalyzer(
        Domain domain,
        AnalysisResult? analysis = null,
        AnalysisContext? context = null,
        TypeMappingRegistry? typeMaps = null,
        IReadOnlyList<IStorageConvention>? conventions = null) {
        _domain = domain;
        _analysis = analysis;
        _context = context;
        _typeMaps = typeMaps ?? new TypeMappingRegistry();
        _conventions = conventions ?? [];
        _dialect = _conventions.Select(static convention => convention.Dialect).FirstOrDefault(static dialect => dialect is not null)
            ?? StorageDialect.Generic;
        _valueTypeNames = domain.Types.OfType<Poly.DomainModeling.Ontology.ValueType>()
            .Select(v => v.Name)
            .ToHashSet(StringComparer.Ordinal);

        // Prefer live pipeline bags; fall back to a completed AnalysisResult when
        // StoragePass is constructed standalone with that result.
        var lookup = context?.GetTypeLookup(domain)
            ?? analysis?.GetTypeLookup(domain)
            ?? context?.GetTypeLookup()
            ?? analysis?.GetTypeLookup();
        if (lookup is not null) {
            _entities = lookup.Entities.ToList();
            _entityLookup = lookup.Types
                .Where(kvp => kvp.Value is Entity)
                .ToDictionary(kvp => kvp.Key, kvp => (Entity)kvp.Value, StringComparer.Ordinal);
            // amu-w2-1 / review F4: with analysis present the DTLM is the single
            // source for enum classification too — no domain tree scan.
            _enumTypeNames = lookup.Types
                .Where(kvp => kvp.Value is EnumType)
                .Select(kvp => kvp.Key)
                .ToHashSet(StringComparer.Ordinal);
        }
        else {
            _entities = domain.Types.OfType<Entity>().ToList();
            _entityLookup = _entities.ToDictionary(e => e.Name, StringComparer.Ordinal);
            // Analysis-absent residual (standalone / reduced contract only).
            _enumTypeNames = null;
        }

        _relationships = (context?.GetAllRelationships(domain)
            ?? analysis?.GetAllRelationships(domain)
            ?? domain.Types.OfType<Entity>().SelectMany(e => e.Navigations))
            .Where(relationship => !DirectRelationshipFacts.IsCrossDomain(domain, relationship))
            .ToList();
    }

    public StorageModel Analyze(AggregateModel? aggregate = null, EffectTopology? topology = null) {
        var aggLookup = aggregate?.Entities.ToDictionary(e => e.Name, StringComparer.Ordinal);
        var storageEntities = new List<StorageEntity>();
        var foreignKeyProofs = BuildProvenForeignKeys();

        foreach (var entity in _entities) {
            if (ActorStorageModeOf(entity) == ActorStorageMode.PrincipalOnly)
                continue;
            storageEntities.Add(BuildStorageEntity(entity, aggLookup, topology, foreignKeyProofs));
        }

        var scopedUniqueIndexes = DeriveScopedUniqueIndexes(storageEntities);

        var rels = _relationships.Select(r => new StorageRelationship(r)).ToList();
        return new StorageModel(_domain.Name, storageEntities, rels) {
            Dialect = _dialect,
            ScopedUniqueIndexes = scopedUniqueIndexes,
            ActorStorage = BuildActorStorageContracts(storageEntities),
        };
    }

    private ActorStorageMode? ActorStorageModeOf(Entity entity) {
        if (entity.Actor is not { } actor)
            return null;
        return StructureOf(entity)?.ActorStorage
            ?? actor.ClassifyStorage(entity, ActorMetadata.IsReferencedAsEntity(entity, _domain));
    }

    private IReadOnlyList<ActorStorageContract> BuildActorStorageContracts(
        IReadOnlyList<StorageEntity> storageEntities) {
        var stores = storageEntities.ToDictionary(store => store.Name, StringComparer.Ordinal);
        var contracts = new List<ActorStorageContract>();
        foreach (var entity in _entities) {
            if (entity.Actor is not { } actor)
                continue;
            var meta = StructureOf(entity);
            var mode = meta?.ActorStorage
                ?? actor.ClassifyStorage(entity, ActorMetadata.IsReferencedAsEntity(entity, _domain));
            if (mode == ActorStorageMode.PrincipalOnly) {
                contracts.Add(new ActorStorageContract(
                    entity.Name, mode, TableName: null, actor.PrincipalKeyProperty,
                    actor.ClaimProperties, [], SharedKeyLink: false));
                continue;
            }
            var store = stores[entity.Name];
            IReadOnlyList<string> columns = mode == ActorStorageMode.PrincipalSnapshot
                ? [actor.PrincipalKeyProperty, .. actor.ClaimProperties]
                : [.. store.Columns.Select(column => column.Name)];
            contracts.Add(new ActorStorageContract(
                entity.Name, mode, store.TableName, actor.PrincipalKeyProperty,
                actor.ClaimProperties, columns, SharedKeyLink: true));
        }
        return contracts;
    }

    private sealed record ForeignKeyProof(string ForeignKeyPropertyName, string PrincipalKeyPropertyName);

    /// <summary>
    /// Proves a scalar property already holds a reference navigation's target key, so the EF mapping
    /// can reuse the existing column instead of adding a duplicate shadow FK. A proof requires:
    /// a single-column principal key; every create site of the dependent that binds the navigation also
    /// binds exactly one same-typed scalar to <c>nav &lt;key&gt;</c> (same root parameter); no effect
    /// assigns the scalar or links/unlinks the navigation independently; and the scalar's requiredness
    /// matches the relationship's. Anything else leaves the mapping on EF's shadow FK.
    /// </summary>
    private Dictionary<(string Entity, string Relationship), ForeignKeyProof> BuildProvenForeignKeys() {
        var result = new Dictionary<(string Entity, string Relationship), ForeignKeyProof>();
        var creates = new Dictionary<string, List<IReadOnlyList<PropertyBinding>>>(StringComparer.Ordinal);
        var mutations = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var owner in _entities) {
            var mutated = mutations.TryGetValue(owner.Name, out var existing) ? existing : mutations[owner.Name] = new HashSet<string>(StringComparer.Ordinal);
            foreach (var effect in EffectsOf(owner)) {
                switch (effect) {
                    case CreateEntityInstance create:
                        AddCreate(create.Type.TypeName, create.Initializers);
                        break;
                    case CreateEntityInRelationshipEffect createIn: {
                            var target = createIn.ResolvedTargetType?.TypeName
                                ?? _relationships.FirstOrDefault(r =>
                                    string.Equals(r.Source.TypeName, owner.Name, StringComparison.Ordinal)
                                    && string.Equals(r.Name, createIn.RelationshipName, StringComparison.Ordinal))?.Target.TypeName;
                            if (target is not null)
                                AddCreate(target, createIn.Initializers);
                            break;
                        }
                    case AssignEffect assign when assign.Target is PropertyAccess property:
                        mutated.Add(property.Name);
                        break;
                    case LinkEffect link:
                        mutated.Add(link.RelationshipName);
                        break;
                    case UnlinkEffect unlink:
                        mutated.Add(unlink.RelationshipName);
                        break;
                }
            }
        }
        void AddCreate(string entityName, IReadOnlyList<PropertyBinding> initializers) {
            if (!creates.TryGetValue(entityName, out var list))
                creates[entityName] = list = [];
            list.Add(initializers);
        }

        foreach (var entity in _entities) {
            if (!creates.TryGetValue(entity.Name, out var sites) || sites.Count == 0)
                continue;
            foreach (var rel in _relationships.Where(r =>
                         string.Equals(r.Source.TypeName, entity.Name, StringComparison.Ordinal)
                         && r.Cardinality is RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne)) {
                if (!_entityLookup.TryGetValue(rel.Target.TypeName, out var target))
                    continue;
                if (PrincipalKeyProperty(target) is not { } principalKey)
                    continue;
                var candidates = EffectiveProperties(entity)
                    .Where(property => string.Equals(property.Type.TypeName, principalKey.Type.TypeName, StringComparison.Ordinal))
                    .Select(property => property.Name)
                    .ToHashSet(StringComparer.Ordinal);
                if (candidates.Count == 0)
                    continue;
                foreach (var initializers in sites) {
                    var navBinding = FindBinding(initializers, rel.Name);
                    if (navBinding is null || BareRoot(navBinding.Expression) is not { } root) {
                        candidates.Clear();
                        break;
                    }
                    foreach (var candidate in candidates.ToList()) {
                        var scalarBinding = FindBinding(initializers, candidate);
                        if (scalarBinding is null
                            || !MatchesNavigationKey(scalarBinding.Expression, root, principalKey.Name))
                            candidates.Remove(candidate);
                    }
                    if (candidates.Count == 0)
                        break;
                }
                if (candidates.Count != 1)
                    continue;
                var scalar = candidates.Single();
                var entityMutations = mutations.GetValueOrDefault(entity.Name);
                if (entityMutations is not null
                    && (entityMutations.Contains(scalar) || entityMutations.Contains(rel.Name)))
                    continue;
                result[(entity.Name, rel.Name)] = new ForeignKeyProof(scalar, principalKey.Name);
            }
        }
        return result;
    }

    private Property? PrincipalKeyProperty(Entity entity) {
        if (entity.KeyProperties.Count > 1)
            return null;
        var keyName = entity.KeyProperties.Count == 1 ? entity.KeyProperties[0] : "Id";
        return TryGetEffectiveProperty(entity, keyName, out var property) ? property : null;
    }

    private static PropertyBinding? FindBinding(IReadOnlyList<PropertyBinding> initializers, string propertyName) =>
        initializers.FirstOrDefault(binding => string.Equals(binding.PropertyName, propertyName, StringComparison.Ordinal));

    private static string? BareRoot(DomainExpression expression) => expression switch {
        ParameterAccess parameter => parameter.Name,
        PropertyAccess property => property.Name,
        _ => null,
    };

    private static bool MatchesNavigationKey(DomainExpression expression, string root, string keyName) =>
        expression is RelationshipNavigation
        {
            RelationshipName: var name,
            TargetProperty: PropertyAccess { Name: var leaf },
        }
        && string.Equals(name, root, StringComparison.Ordinal)
        && string.Equals(leaf, keyName, StringComparison.Ordinal);

    private static IEnumerable<Effect> EffectsOf(Entity entity) {
        IEnumerable<Effect> Flatten(IEnumerable<Effect> effects) {
            foreach (var effect in effects) {
                yield return effect;
                switch (effect) {
                    case ConditionalEffect conditional:
                        foreach (var nested in Flatten(conditional.ThenEffects))
                            yield return nested;
                        if (conditional.ElseEffects is { } otherwise)
                            foreach (var nested in Flatten(otherwise))
                                yield return nested;
                        break;
                    case CompositeEffect composite:
                        foreach (var nested in Flatten(composite.Effects))
                            yield return nested;
                        break;
                    case ForEachEffect loop:
                        foreach (var nested in Flatten(loop.Body))
                            yield return nested;
                        break;
                }
            }
        }
        foreach (var action in entity.Actions)
            foreach (var effect in Flatten(action.Effects))
                yield return effect;
        foreach (var stage in entity.Stages) {
            foreach (var action in stage.Actions)
                foreach (var effect in Flatten(action.Effects))
                    yield return effect;
            foreach (var effect in Flatten(stage.OnEntryEffects))
                yield return effect;
            foreach (var effect in Flatten(stage.OnExitEffects))
                yield return effect;
            foreach (var subscription in stage.Subscriptions)
                foreach (var effect in Flatten(subscription.Effects))
                    yield return effect;
        }
        foreach (var subscription in entity.Subscriptions)
            foreach (var effect in Flatten(subscription.Effects))
                yield return effect;
    }

    /// <summary>Recognised annotation keywords for storage facets.</summary>
    internal const string ColumnAnnotationKeyword = "column";
    internal const string TableAnnotationKeyword = "table";

    /// <summary>
    /// Reads the last <c>column("NAME" [, "TYPE"])</c> on property facets (last wins).
    /// Empty/whitespace names and malformed shapes are reported at the property's
    /// <see cref="Node"/> position in the analysis pipeline (fail closed).
    /// </summary>
    private (string? ColumnName, string? ColumnType) ResolveColumnAnnotation(Property property) {
        ArgumentNullException.ThrowIfNull(property);
        string? name = null;
        string? type = null;
        var sawColumn = false;

        foreach (var facet in property.Facets) {
            if (facet is not Annotation ann
                || !string.Equals(ann.Name, ColumnAnnotationKeyword, StringComparison.Ordinal)) {
                continue;
            }

            sawColumn = true;
            name = null;
            type = null;

            if (ann.Arguments.Count is < 1 or > 2
                || !ann.Arguments.ContainsKey("0")
                || ann.Arguments.Keys.Any(static key => key is not ("0" or "1"))) {
                ReportAnnotationError(property,
                    $"Property '{property.Name}': column annotation takes one or two arguments: column(\"NAME\" [, \"TYPE\"]).");
                continue;
            }

            if (!ann.Arguments.TryGetValue("0", out var arg0)) {
                ReportAnnotationError(property,
                    $"Property '{property.Name}': column annotation requires a non-empty name argument.");
                continue;
            }
            if (arg0 is not AnnotationString nameStr || string.IsNullOrWhiteSpace(nameStr.Value)) {
                ReportAnnotationError(property,
                    $"Property '{property.Name}': column annotation argument 0 must be a non-empty string.");
                continue;
            }
            name = nameStr.Value;

            if (ann.Arguments.TryGetValue("1", out var arg1)) {
                if (arg1 is not AnnotationString typeStr || string.IsNullOrWhiteSpace(typeStr.Value)) {
                    ReportAnnotationError(property,
                        $"Property '{property.Name}': column annotation argument 1 must be a non-empty string when present.");
                    name = null;
                    continue;
                }
                type = typeStr.Value;
            }
        }

        return sawColumn ? (name, type) : (null, null);
    }

    /// <summary>
    /// Reads the last <c>table("NAME")</c> on entity facets (last wins).
    /// Empty/whitespace names and malformed shapes are reported at the entity's
    /// position in the analysis pipeline (fail closed).
    /// </summary>
    private string? ResolveTableAnnotation(Entity entity) {
        ArgumentNullException.ThrowIfNull(entity);
        string? tableName = null;
        var sawTable = false;

        foreach (var facet in entity.Facets) {
            if (facet is not Annotation ann
                || !string.Equals(ann.Name, TableAnnotationKeyword, StringComparison.Ordinal)) {
                continue;
            }

            sawTable = true;
            tableName = null;
            if (ann.Arguments.Count != 1
                || !ann.Arguments.TryGetValue("0", out var arg0)
                || arg0 is not AnnotationString nameStr
                || string.IsNullOrWhiteSpace(nameStr.Value)) {
                ReportAnnotationError(entity,
                    $"Entity '{entity.Name}': table annotation requires a non-empty name argument.");
                continue;
            }
            tableName = nameStr.Value;
        }

        return sawTable ? tableName : null;
    }

    private void ReportAnnotationError(Node node, string message) {
        if (_context is null)
            throw new InvalidOperationException(message);
        _context.ReportDiagnostic(node, DiagnosticSeverity.Error, message, StorageDiagnosticCodes.InvalidAnnotation);
    }

    private void ReportColumnError(Node node, string message, string code) {
        if (_context is null)
            throw new InvalidOperationException(message);
        _context.ReportDiagnostic(node, DiagnosticSeverity.Error, message, code);
    }

    private StorageEntity BuildStorageEntity(
        Entity entity,
        Dictionary<string, AggregateEntity>? aggLookup,
        EffectTopology? topology,
        Dictionary<(string Entity, string Relationship), ForeignKeyProof> foreignKeyProofs) {
        // amu-w2-1: context bag first (full pipeline), priorAnalysis fallback (standalone).
        var meta = StructureOf(entity);
        var agg = aggLookup?.GetValueOrDefault(entity.Name);

        Property? keyProperty;
        string keyName;
        string keyClrType;
        bool isRoot;
        bool hasStages;
        string? stagePropertyName = null;
        string? stageEnumTypeName = null;

        if (meta is not null) {
            // A stored actor is keyed by its principal key property (the shared-key link of
            // #1504 slice 2): that property is the table's primary key, not a synthetic one.
            var actorKeyName = entity.Actor?.PrincipalKeyProperty;
            keyProperty = actorKeyName is not null
                && TryGetEffectiveProperty(entity, actorKeyName, out var foundActorKey)
                    ? foundActorKey
                    : meta.KeyPropertyName is not null
                        && TryGetEffectiveProperty(entity, meta.KeyPropertyName, out var foundKey)
                        ? foundKey
                        : null;
            keyName = actorKeyName is not null
                ? DomainTypeMapping.ToCamelCase(actorKeyName)
                : meta.KeyPropertyName is not null
                    ? DomainTypeMapping.ToCamelCase(meta.KeyPropertyName) : "id";
            // The storage key's CLR type is this registry's answer: it owns the target spelling and
            // the no-target host fallback, so it cannot disagree with the column types in the same model.
            keyClrType = keyProperty is not null
                ? _typeMaps.ToClrTypeName(keyProperty.Type.TypeName)
                : actorKeyName is not null ? _typeMaps.ToClrTypeName("Text") : "int";
            // The aggregate resolves ownership cross-entity; when it exists it is the
            // truth (a parentless entity is a root there). Structure alone cannot know.
            isRoot = agg?.IsRoot ?? meta.IsRoot;
            hasStages = meta.HasStages;
            if (hasStages) {
                stagePropertyName = "CurrentStage";
                stageEnumTypeName = meta.StageEnumTypeName;
            }
        }
        else {
            var uniqueProp = EffectiveProperties(entity).FirstOrDefault(p =>
                p.Constraints.Any(c => c is UniqueConstraint));
            keyProperty = uniqueProp;
            keyName = uniqueProp is not null
                ? DomainTypeMapping.ToCamelCase(uniqueProp.Name) : "id";
            keyClrType = uniqueProp is not null
                ? _typeMaps.ToClrTypeName(uniqueProp.Type.TypeName) : "int";
            isRoot = agg?.IsRoot ?? !HasRequiredEntityRef(entity);
            var stageEnumType = _domain.Types.OfType<EnumType>()
                .FirstOrDefault(e => e.Name == StageEnumName.Default(entity.Name));
            if (!EntityStructureFacts.IsImplicitStage(entity, _domain)
                && (stageEnumType is not null || entity.Stages.Count > 0)) {
                hasStages = true;
                stagePropertyName = "CurrentStage";
                stageEnumTypeName = stageEnumType?.Name ?? StageEnumName.Default(entity.Name);
            }
            else {
                hasStages = false;
            }
        }

        var aggregateParentName = agg?.AggregateParentName;
        var verifiedRanges = ComputeVerifiedRanges(entity);
        var (columns, collectionNavs, referenceNavs) = ClassifyProperties(entity, verifiedRanges, foreignKeyProofs);
        var foreignKeys = BuildForeignKeys(entity, agg, aggLookup);
        var subscriptionLists = DetectSubscriptionLists(entity.Name, collectionNavs, topology);

        // P2: Apply table annotation override
        var tableName = ResolveTableAnnotation(entity);

        var storageEntity = new StorageEntity(
            entity,
            keyName,
            keyClrType,
            keyProperty,
            isRoot,
            aggregateParentName,
            hasStages,
            stagePropertyName,
            stageEnumTypeName,
            columns,
            collectionNavs,
            referenceNavs,
            foreignKeys,
            subscriptionLists,
            tableName,
            BuildKeyIndex(entity, columns));

        // P2: Apply convention chain
        foreach (var conv in _conventions) {
            var projected = conv.ProjectEntity(entity, storageEntity);
            if (projected is not null)
                storageEntity = projected;
        }

        // Validate final names after every projecting convention has run.
        foreach (var conv in _conventions)
            conv.Validate(storageEntity);

        // The vendor pack answers whether its dialect can index each final unique column.
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var col in storageEntity.Columns) {
            if (!col.IsUnique || _conventions.All(conv => conv.IsUniqueKeyIndexable(col)))
                continue;
            var message = col.DomainType is "Text" or "String"
                ? $"Column '{entity.Name}.{col.Name}' is unique but has no length: a {col.ColumnType} column "
                    + "cannot be a unique index key on this provider. Give the property a length, for example length(1, 255)."
                : $"Column '{entity.Name}.{col.Name}' is unique but its {col.ColumnType} column "
                    + "cannot be a unique index key on this provider.";
            ReportColumnError(col.Source, message, StorageDiagnosticCodes.UnindexableUnique);
            rejected.Add(col.Name);
        }

        // A declared key(...) is the entity's identity invariant, so each of its final columns must
        // be indexable on the provider too (#1625). A single-column key over an already-unique
        // column was checked above; never report the same column twice.
        if (storageEntity.KeyIndex is { } keyIndex) {
            foreach (var keyColumn in keyIndex.Columns) {
                var col = storageEntity.Columns.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, keyColumn.Name, StringComparison.Ordinal))
                    ?? keyColumn;
                // Vendor conventions answer "can this column be a unique index key?"; their predicate
                // reads IsUnique only to skip columns nothing asked about, so probe a key column that
                // is not itself declared `unique` as an index key.
                var probe = col.IsUnique
                    ? col
                    : new StorageColumn(col.Source, col.ColumnType, col.ClrTypeName, col.IsEnum,
                        col.IsRequired, col.HasDefault, isUnique: true, col.MaxLength, col.ColumnName,
                        col.VerifiedRange, col.IsRangeVerified, col.IsColumnTypeDeclared);
                if (rejected.Contains(col.Name)
                    || _conventions.All(conv => conv.IsUniqueKeyIndexable(probe)))
                    continue;
                var message = col.DomainType is "Text" or "String"
                    ? $"Column '{entity.Name}.{col.Name}' is part of the declared key but has no length: a {col.ColumnType} column "
                        + "cannot be a unique index key on this provider. Give the property a length, for example length(1, 255)."
                    : $"Column '{entity.Name}.{col.Name}' is part of the declared key but its {col.ColumnType} column "
                        + "cannot be a unique index key on this provider.";
                ReportColumnError(col.Source, message, StorageDiagnosticCodes.UnindexableUnique);
                rejected.Add(col.Name);
            }
        }

        return storageEntity;
    }

    /// <summary>
    /// Scoped uniqueness guards (#1626) derive one composite unique index over the child key
    /// columns and the owning foreign-key column(s). The fact is derived here once and published
    /// on <see cref="StorageModel"/> so every consumer agrees. A derived index is emitted only
    /// when every write path that can insert or rewrite the child's key/FK is provably covered by
    /// the same guard+initializer pairing and the provider can index every column of it; otherwise
    /// the guard stays on loaded data and parent optimistic concurrency.
    /// </summary>
    private IReadOnlyList<ScopedUniqueIndex> DeriveScopedUniqueIndexes(IReadOnlyList<StorageEntity> storageEntities) {
        var stores = storageEntities.ToDictionary(store => store.Name, StringComparer.Ordinal);
        var result = new List<ScopedUniqueIndex>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parent in _entities) {
            if (!stores.TryGetValue(parent.Name, out var parentStore))
                continue;
            foreach (var (action, stageName) in ActionsOf(parent)) {
                var created = new HashSet<string>(StringComparer.Ordinal);
                CollectCreatedCollections(action.Effects, created);
                if (created.Count == 0)
                    continue;
                var policies = ApplicablePolicies(parent, action, stageName);
                foreach (var policy in policies) {
                    foreach (var none in NoneExpressionsOf(parent, policy.Expression, new HashSet<string>(StringComparer.Ordinal))) {
                        if (!created.Contains(none.RelationshipName))
                            continue;
                        var navigation = parent.Navigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, none.RelationshipName, StringComparison.Ordinal)
                            && candidate.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany);
                        if (navigation is null || navigation.Cardinality != RelationshipCardinality.OneToMany)
                            continue;
                        var storageNavigation = parentStore.CollectionNavigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Source.Name, none.RelationshipName, StringComparison.Ordinal));
                        if (storageNavigation is null
                            || !_entityLookup.TryGetValue(navigation.Target.TypeName, out var child)
                            || !stores.TryGetValue(child.Name, out var childStore))
                            continue;
                        var keyBindings = ChildKeyBindings(child, none.Body);
                        if (keyBindings is null || keyBindings.Count == 0)
                            continue;
                        if (!AllWritePathsCovered(parent, child, none.RelationshipName, keyBindings))
                            continue;
                        var keyProperties = keyBindings.Select(binding => binding.Property).ToList();
                        var keyColumns = new List<StorageColumn>(keyProperties.Count);
                        var valid = true;
                        foreach (var propertyName in keyProperties) {
                            var column = childStore.Columns.FirstOrDefault(candidate =>
                                string.Equals(candidate.Name, propertyName, StringComparison.OrdinalIgnoreCase));
                            if (column is null || !column.IsRequired) {
                                valid = false;
                                break;
                            }
                            keyColumns.Add(column);
                        }
                        if (!valid)
                            continue;
                        // A single unique child column or a declared child key over a subset of the
                        // key properties already enforces this uniqueness globally.
                        if (keyColumns.Any(column => column.IsUnique))
                            continue;
                        var keyColumnNames = keyColumns
                            .Select(column => column.Name)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        if (childStore.KeyIndex is { IsUnique: true } keyIndex
                            && keyIndex.Columns.All(column => keyColumnNames.Contains(column.Name)))
                            continue;
                        if (!TryOwningForeignKeyProperties(
                                parent, parentStore, childStore, storageNavigation,
                                out var foreignKeyProperties, out var foreignKeyColumns))
                            continue;
                        var indexColumns = new List<StorageColumn>(keyColumns);
                        foreach (var foreignKeyColumn in foreignKeyColumns) {
                            var match = childStore.Columns.FirstOrDefault(column =>
                                string.Equals(column.Name, foreignKeyColumn, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(column.ColumnName, foreignKeyColumn, StringComparison.OrdinalIgnoreCase));
                            if (match is not null)
                                indexColumns.Add(match);
                        }
                        // S5: an unindexable derived column is skipped, not a compile error; the
                        // derived index is an optimization over the guard and parent concurrency.
                        if (indexColumns.Any(column => !_conventions.All(conv => conv.IsUniqueKeyIndexable(ProbeUniqueColumn(column)))))
                            continue;
                        var keyClrProperties = keyColumns
                            .Select(column => DomainTypeMapping.ToPascalCase(column.Name))
                            .ToList();
                        var properties = keyClrProperties.Concat(foreignKeyProperties.Select(DomainTypeMapping.ToPascalCase))
                            .Distinct(StringComparer.Ordinal)
                            .ToList();
                        var columns = keyColumns.Select(column => column.ColumnName)
                            .Concat(foreignKeyColumns)
                            .ToList();
                        var dedupeKey = child.Name + ":" + string.Join("|",
                            properties.OrderBy(name => name, StringComparer.Ordinal));
                        if (!seen.Add(dedupeKey))
                            continue;
                        result.Add(new ScopedUniqueIndex(
                            child.Name, childStore.TableName, properties, columns, keyClrProperties));
                    }
                }
            }
        }
        return result;
    }

    private static StorageColumn ProbeUniqueColumn(StorageColumn col) =>
        col.IsUnique
            ? col
            : new StorageColumn(col.Source, col.ColumnType, col.ClrTypeName, col.IsEnum,
                col.IsRequired, col.HasDefault, isUnique: true, col.MaxLength, col.ColumnName,
                col.VerifiedRange, col.IsRangeVerified, col.IsColumnTypeDeclared);

    private static IEnumerable<(Poly.DomainModeling.Ontology.Action Action, string? StageName)> ActionsOf(Entity entity) {
        foreach (var action in entity.Actions)
            yield return (action, null);
        foreach (var stage in entity.Stages)
            foreach (var action in stage.Actions)
                yield return (action, stage.Name);
    }

    private static IEnumerable<Policy> ApplicablePolicies(
        Entity entity, Poly.DomainModeling.Ontology.Action action, string? stageName) =>
        action.Policies.Concat(stageName is not null
            ? entity.Stages.Where(stage => string.Equals(stage.Name, stageName, StringComparison.Ordinal))
                .SelectMany(stage => stage.Policies)
            : []);

    private static void CollectCreatedCollections(IEnumerable<Effect> effects, HashSet<string> into) {
        foreach (var effect in FlattenEffects(effects)) {
            if (effect is CreateEntityInRelationshipEffect createIn)
                into.Add(createIn.RelationshipName);
        }
    }

    private static IEnumerable<Effect> FlattenEffects(IEnumerable<Effect> effects) {
        foreach (var effect in effects) {
            yield return effect;
            switch (effect) {
                case CompositeEffect composite:
                    foreach (var nested in FlattenEffects(composite.Effects))
                        yield return nested;
                    break;
                case ConditionalEffect conditional:
                    foreach (var nested in FlattenEffects(conditional.ThenEffects))
                        yield return nested;
                    if (conditional.ElseEffects is { Count: > 0 } otherwise)
                        foreach (var nested in FlattenEffects(otherwise))
                            yield return nested;
                    break;
                case ForEachEffect loop:
                    foreach (var nested in FlattenEffects(loop.Body))
                        yield return nested;
                    break;
            }
        }
    }

    private static IEnumerable<Effect> NonActionEffectsOf(Entity entity) {
        foreach (var stage in entity.Stages) {
            foreach (var effect in FlattenEffects(stage.OnEntryEffects))
                yield return effect;
            foreach (var effect in FlattenEffects(stage.OnExitEffects))
                yield return effect;
            foreach (var subscription in stage.Subscriptions)
                foreach (var effect in FlattenEffects(subscription.Effects))
                    yield return effect;
        }
        foreach (var subscription in entity.Subscriptions)
            foreach (var effect in FlattenEffects(subscription.Effects))
                yield return effect;
    }

    private IEnumerable<NoneExpr> NoneExpressionsOf(
        Entity scope, DomainExpression expression, HashSet<string> activePolicies) {
        switch (expression) {
            case NoneExpr none:
                yield return none;
                yield break;
            case Poly.DomainModeling.Ontology.And and:
                foreach (var found in NoneExpressionsOf(scope, and.Left, activePolicies))
                    yield return found;
                foreach (var found in NoneExpressionsOf(scope, and.Right, activePolicies))
                    yield return found;
                yield break;
            case PropertyAccess property: {
                    if (EffectiveProperties(scope).Any(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal)))
                        yield break;
                    var policy = scope.Policies
                        .Concat(scope.Stages.SelectMany(stage => stage.Policies))
                        .FirstOrDefault(candidate => !candidate.IsInlineGuard
                            && string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
                    if (policy is null)
                        yield break;
                    var key = scope.Name + "." + policy.Name;
                    if (!activePolicies.Add(key))
                        yield break;
                    try {
                        foreach (var found in NoneExpressionsOf(scope, policy.Expression, activePolicies))
                            yield return found;
                    }
                    finally {
                        activePolicies.Remove(key);
                    }
                    yield break;
                }
        }
    }

    private IReadOnlyList<(string Property, DomainExpression Value)>? ChildKeyBindings(
        Entity child, DomainExpression body) {
        var comparisons = new List<Comparison>();
        if (!FlattenEqualityConjunction(body, comparisons))
            return null;
        var bindings = new List<(string Property, DomainExpression Value)>();
        foreach (var comparison in comparisons) {
            if (comparison.Kind != ComparisonKind.Equal)
                return null;
            var leftIsChild = IsChildProperty(child, comparison.Left, out var leftName);
            var rightIsChild = IsChildProperty(child, comparison.Right, out var rightName);
            if (leftIsChild == rightIsChild)
                return null;
            var name = leftIsChild ? leftName : rightName;
            var other = leftIsChild ? comparison.Right : comparison.Left;
            if (ReferencesChildProperty(child, other))
                return null;
            if (!bindings.Any(binding => string.Equals(binding.Property, name, StringComparison.Ordinal)))
                bindings.Add((name, other));
        }
        return bindings;
    }

    /// <summary>
    /// A database unique index constrains every insert and every rewrite of the child table's key
    /// or owning foreign key, not only the guarded action that derived it. Emit it only when every
    /// action and effect in the domain that can insert the child, assign one of its guarded key
    /// properties, or change its guarded relationship is covered by the same guard+initializer
    /// pairing; anything else stays on loaded data and parent optimistic concurrency.
    /// </summary>
    private bool AllWritePathsCovered(
        Entity parent,
        Entity child,
        string relationshipName,
        IReadOnlyList<(string Property, DomainExpression Value)> expected) {
        var keyProperties = expected.Select(binding => binding.Property).ToHashSet(StringComparer.Ordinal);
        foreach (var owner in _entities) {
            foreach (var (action, stageName) in ActionsOf(owner)) {
                var creates = new List<IReadOnlyList<PropertyBinding>>();
                foreach (var effect in FlattenEffects(action.Effects)) {
                    switch (effect) {
                        case CreateEntityInRelationshipEffect createIn: {
                                var target = ResolveCreateInTarget(owner, createIn);
                                if (target is null) {
                                    if (owner.Name == parent.Name
                                        && string.Equals(createIn.RelationshipName, relationshipName, StringComparison.Ordinal))
                                        return false;
                                    break;
                                }
                                if (!string.Equals(target, child.Name, StringComparison.Ordinal))
                                    break;
                                var guardedRelationship = owner.Name == parent.Name
                                    && string.Equals(createIn.RelationshipName, relationshipName, StringComparison.Ordinal);
                                if (!guardedRelationship)
                                    return false;
                                creates.Add(createIn.Initializers);
                                break;
                            }
                        case CreateEntityInstance create:
                            if (string.Equals(create.Type.TypeName, child.Name, StringComparison.Ordinal)) {
                                var guardedRelationship = owner.Name == parent.Name
                                    && string.Equals(create.RelationshipName, relationshipName, StringComparison.Ordinal);
                                if (!guardedRelationship)
                                    return false;
                                creates.Add(create.Initializers);
                            }
                            break;
                        case AssignEffect assign
                            when owner.Name == child.Name && AssignTargetsChildKey(assign, keyProperties):
                            return false;
                        case AssignEffect { Target: RelationshipNavigation }:
                            return false;
                        case LinkEffect or UnlinkEffect:
                            return false;
                    }
                }
                if (creates.Count == 0)
                    continue;
                if (owner.Name != parent.Name)
                    return false;
                if (!ActionGuardCovers(owner, action, stageName, relationshipName, child, keyProperties, creates))
                    return false;
            }
            foreach (var effect in NonActionEffectsOf(owner)) {
                switch (effect) {
                    case CreateEntityInRelationshipEffect createIn:
                        if (string.Equals(ResolveCreateInTarget(owner, createIn), child.Name, StringComparison.Ordinal))
                            return false;
                        break;
                    case CreateEntityInstance create:
                        if (string.Equals(create.Type.TypeName, child.Name, StringComparison.Ordinal))
                            return false;
                        break;
                    case AssignEffect assign
                        when owner.Name == child.Name && AssignTargetsChildKey(assign, keyProperties):
                        return false;
                    case AssignEffect { Target: RelationshipNavigation }:
                        return false;
                    case LinkEffect or UnlinkEffect:
                        return false;
                }
            }
        }
        return true;
    }

    private string? ResolveCreateInTarget(Entity owner, CreateEntityInRelationshipEffect createIn) =>
        createIn.ResolvedTargetType?.TypeName
        ?? _relationships.FirstOrDefault(relationship =>
            string.Equals(relationship.Source.TypeName, owner.Name, StringComparison.Ordinal)
            && string.Equals(relationship.Name, createIn.RelationshipName, StringComparison.Ordinal))?.Target.TypeName;

    private static bool AssignTargetsChildKey(AssignEffect assign, HashSet<string> keyProperties) =>
        assign.Target switch {
            PropertyAccess property => keyProperties.Contains(property.Name),
            RelationshipNavigation => true,
            _ => false,
        };

    private bool ActionGuardCovers(
        Entity owner,
        Poly.DomainModeling.Ontology.Action action,
        string? stageName,
        string relationshipName,
        Entity child,
        HashSet<string> keyProperties,
        IReadOnlyList<IReadOnlyList<PropertyBinding>> creates) {
        foreach (var policy in ApplicablePolicies(owner, action, stageName)) {
            foreach (var none in NoneExpressionsOf(owner, policy.Expression, new HashSet<string>(StringComparer.Ordinal))) {
                if (!string.Equals(none.RelationshipName, relationshipName, StringComparison.Ordinal))
                    continue;
                var candidate = ChildKeyBindings(child, none.Body);
                if (candidate is null
                    || candidate.Count != keyProperties.Count
                    || !candidate.All(binding => keyProperties.Contains(binding.Property)))
                    continue;
                var guardText = candidate.ToDictionary(
                    binding => binding.Property,
                    binding => StructuralExpressionPrinter.PrintExpression(binding.Value),
                    StringComparer.Ordinal);
                if (creates.All(initializers => CreateMatchesGuard(initializers, guardText, keyProperties)))
                    return true;
            }
        }
        return false;
    }

    private static bool CreateMatchesGuard(
        IReadOnlyList<PropertyBinding> initializers,
        IReadOnlyDictionary<string, string> guardText,
        HashSet<string> keyProperties) {
        foreach (var property in keyProperties) {
            if (!initializers.Any(initializer =>
                    string.Equals(initializer.PropertyName, property, StringComparison.Ordinal)))
                return false;
        }
        foreach (var initializer in initializers) {
            if (!keyProperties.Contains(initializer.PropertyName))
                continue;
            if (!guardText.TryGetValue(initializer.PropertyName, out var text)
                || !string.Equals(
                    text,
                    StructuralExpressionPrinter.PrintExpression(initializer.Expression),
                    StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private bool TryOwningForeignKeyProperties(
        Entity parent,
        StorageEntity parentStore,
        StorageEntity childStore,
        StorageNavigation navigation,
        out IReadOnlyList<string> properties,
        out IReadOnlyList<string> columns) {
        properties = [];
        columns = [];
        StorageNavigation? reference = null;
        if (navigation.InversePropertyName is { } inversePropertyName) {
            reference = childStore.ReferenceNavigations.FirstOrDefault(candidate =>
                string.Equals(candidate.PropertyName, inversePropertyName, StringComparison.Ordinal));
        }
        if (reference is not null) {
            if (!reference.ConfiguresForeignKey || reference.OnDelete is null)
                return false;
            if (reference.ForeignKeyPropertyName is { } foreignKeyProperty) {
                var column = childStore.Columns.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, foreignKeyProperty, StringComparison.OrdinalIgnoreCase));
                if (column is null)
                    return false;
                properties = [DomainTypeMapping.ToPascalCase(column.Name)];
                columns = [column.ColumnName];
                return true;
            }
            var shadow = reference.PropertyName + ForeignKeyPrincipalName(parent, parentStore);
            properties = [shadow];
            columns = [shadow];
            return true;
        }
        if (!navigation.ConfiguresForeignKey || navigation.OnDelete is null)
            return false;
        var unidirectionalShadow = parent.Name + ForeignKeyPrincipalName(parent, parentStore);
        properties = [unidirectionalShadow];
        columns = [unidirectionalShadow];
        return true;
    }

    private string ForeignKeyPrincipalName(Entity entity, StorageEntity store) =>
        entity.Actor is { } actor
        && store.Columns.Any(column => string.Equals(column.Name, actor.PrincipalKeyProperty, StringComparison.Ordinal))
            ? actor.PrincipalKeyProperty
            : ShadowKeyName(entity, store);

    private string ShadowKeyName(Entity entity, StorageEntity store) {
        var taken = EffectiveProperties(entity).Any(property => string.Equals(property.Name, "Id", StringComparison.Ordinal))
            || store.Columns.Any(column => string.Equals(column.Name, "Id", StringComparison.Ordinal));
        return taken ? "PolyId" : "Id";
    }

    private static bool FlattenEqualityConjunction(DomainExpression expression, List<Comparison> into) {
        switch (expression) {
            case Poly.DomainModeling.Ontology.And and:
                return FlattenEqualityConjunction(and.Left, into)
                    && FlattenEqualityConjunction(and.Right, into);
            case Comparison comparison:
                into.Add(comparison);
                return true;
            default:
                return false;
        }
    }

    private bool IsChildProperty(Entity child, DomainExpression expression, out string propertyName) {
        if (expression is PropertyAccess property
            && EffectiveProperties(child).Any(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal))) {
            propertyName = property.Name;
            return true;
        }
        propertyName = string.Empty;
        return false;
    }

    private bool ReferencesChildProperty(Entity child, DomainExpression expression) {
        if (expression is PropertyAccess property
            && EffectiveProperties(child).Any(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal)))
            return true;
        return expression.Children.OfType<DomainExpression>()
            .Any(nested => ReferencesChildProperty(child, nested));
    }

    /// <summary>
    /// #405: the declared key as a unique index over its columns, in key order. A keyless entity
    /// yields null; so does a key naming a member with no column (a navigation), whose
    /// foreign-key shape the decision does not state.
    /// </summary>
    private static StorageIndex? BuildKeyIndex(Entity entity, IReadOnlyList<StorageColumn> columns) {
        var key = entity.KeyProperties;
        if (key is null || key.Count == 0)
            return null;
        var keyColumns = new List<StorageColumn>(key.Count);
        foreach (var name in key) {
            var column = columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));
            if (column is null)
                return null;
            keyColumns.Add(column);
        }
        return new StorageIndex(keyColumns, IsUnique: true);
    }

    private (List<StorageColumn> Columns, List<StorageNavigation> Collections, List<StorageNavigation> References)
        ClassifyProperties(
            Entity entity,
            IReadOnlyDictionary<string, (ValueRange? Range, bool Verified)>? verifiedRanges = null,
            Dictionary<(string Entity, string Relationship), ForeignKeyProof>? foreignKeyProofs = null) {
        // amu-w2-1 / review F4: enum classification comes from the DTLM when
        // analysis is present; the tree scan is analysis-absent residual only.
        var enumTypes = _enumTypeNames ?? _domain.Types.OfType<EnumType>()
            .Select(e => e.Name)
            .ToHashSet(StringComparer.Ordinal);
        var columns = new List<StorageColumn>();
        var collections = new List<StorageNavigation>();
        var references = new List<StorageNavigation>();
        // Requiredness is published once by EntityStructureAnalyzer; the tree scan is
        // the analysis-absent fallback for standalone use.
        var requiredPropertyNames = StructureOf(entity)?.RequiredPropertyNames
            ?? EntityStructureFacts.ComputeRequiredPropertyNames(entity);

        foreach (var prop in EffectiveProperties(entity)) {
            var isEntityRef = _entityLookup.ContainsKey(prop.Type.TypeName);
            if (isEntityRef) continue;

            // A domain value type is a contract payload, not a stored property: structural
            // analysis reports DMSTR006, so storage leaves it unmapped instead of asking the
            // type map for a column type a sealed vendor map would refuse to invent.
            if (_valueTypeNames.Contains(prop.Type.TypeName)) continue;

            var isEnum = enumTypes.Contains(prop.Type.TypeName);

            // P2: Column annotation first: an explicit TYPE is the author's declared column
            // type (never consulted against the default map). Otherwise ask the pack's type
            // map; an enum property maps its generated int backing type.
            var (colName, colType) = ResolveColumnAnnotation(prop);
            string columnType;
            if (colType is not null) {
                columnType = colType;
            }
            else if (_typeMaps.RequiresDeclaredSqlColumnType(prop.Type.TypeName)) {
                ReportColumnError(prop,
                    $"Property '{entity.Name}.{prop.Name}': domain type '{prop.Type.TypeName}' has no lossless default "
                    + $"column type on this provider; declare one with column(\"{DomainTypeMapping.ToCamelCase(prop.Name)}\", \"TYPE\") "
                    + "(for example \"decimal(p, s)\").",
                    StorageDiagnosticCodes.LosslessTypeMapping);
                columnType = "unknown";
            }
            else {
                try {
                    columnType = isEnum
                        ? _typeMaps.ToSqlColumnType(EnumColumnBackingDomainType)
                        : _typeMaps.ToSqlColumnType(prop.Type.TypeName);
                }
                catch (InvalidOperationException ex) {
                    ReportColumnError(prop,
                        $"Property '{entity.Name}.{prop.Name}': {ex.Message}",
                        StorageDiagnosticCodes.UnresolvedTypeMapping);
                    columnType = "unknown";
                }
            }
            var baseClrType = isEnum
                ? prop.Type.TypeName
                : _typeMaps.ToClrTypeName(prop.Type.TypeName);

            var lengthConstraint = prop.Constraints.OfType<LengthConstraint>().FirstOrDefault();
            int? maxLength = lengthConstraint is null || lengthConstraint.MaxLength == int.MaxValue
                ? null
                : lengthConstraint.MaxLength;
            var (verifiedRange, verified) = verifiedRanges is not null && verifiedRanges.TryGetValue(prop.Name, out var vr)
                ? vr
                : (null, false);
            var column = new StorageColumn(
                prop,
                columnType,
                baseClrType,
                isEnum,
                requiredPropertyNames.Contains(prop.Name)
                    || !prop.Constraints.OfType<OptionalConstraint>().Any(),
                prop.Constraints.Any(c => c is DefaultValueConstraint),
                prop.Constraints.Any(c => c is UniqueConstraint),
                maxLength,
                columnName: colName,
                verifiedRange: verifiedRange,
                isRangeVerified: verified,
                isColumnTypeDeclared: colType is not null);

            // P2: Apply convention chain
            foreach (var conv in _conventions) {
                var projected = conv.ProjectColumn(prop, column);
                if (projected is not null)
                    column = projected;
            }

            columns.Add(column);
        }

        foreach (var rel in _relationships) {
            if (!string.Equals(rel.Source.TypeName, entity.Name, StringComparison.Ordinal)) continue;
            var isCollection = rel.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
            var inverse = ResolveInverse(rel);
            var (isRequired, onDelete, configures) = DecideForeignKey(rel, inverse);
            ForeignKeyProof? proof = null;
            if (!isCollection
                && foreignKeyProofs is not null
                && foreignKeyProofs.TryGetValue((entity.Name, rel.Name), out var candidateProof)
                && columns.FirstOrDefault(column => string.Equals(column.Name, candidateProof.ForeignKeyPropertyName, StringComparison.Ordinal)) is { } scalarColumn
                && scalarColumn.IsRequired == isRequired)
                proof = candidateProof;
            var navigationPlan = NavigationPlan;
            var used = navigationPlan?.IsUsed(entity.Name, rel.Name) ?? true;
            var emitted = navigationPlan?.IsEmitted(entity.Name, rel.Name) ?? true;
            var isPublic = used
                && DomainAccess.NavigationAccess(entity, new NamedTypeReference(rel.Target.TypeName), _domain)
                    == Poly.Introspection.AccessModifier.Public;
            var nav = new StorageNavigation(
                rel,
                DomainTypeMapping.ToPascalCase(rel.Name),
                isCollection,
                inverse is null ? null : DomainTypeMapping.ToPascalCase(inverse.Name),
                inverse?.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany,
                isRequired,
                onDelete,
                configures) {
                ForeignKeyPropertyName = proof?.ForeignKeyPropertyName,
                PrincipalKeyPropertyName = proof?.PrincipalKeyPropertyName,
                IsPublic = isPublic,
                IsEmitted = emitted,
            };
            if (isCollection) collections.Add(nav);
            else references.Add(nav);
        }

        return (columns, collections, references);
    }

    /// <summary>
    /// The navigation on the target that pairs with <paramref name="rel"/>, resolved once here for every consumer:
    /// the one it declares (<c>via</c>), else the peer that declares it, else the target's only unclaimed navigation
    /// back (an undeclared pair that is ambiguous is already an error in <c>StructuralDomainAnalyzer</c>).
    /// </summary>
    private Relationship? ResolveInverse(Relationship rel) {
        var peers = PeersOf(rel);

        if (rel.Inverse is { Length: > 0 } declared)
            return peers.FirstOrDefault(p => string.Equals(p.Name, declared, StringComparison.Ordinal));

        var declaring = peers.Where(p => string.Equals(p.Inverse, rel.Name, StringComparison.Ordinal)).ToList();
        if (declaring.Count > 0)
            return declaring[0];

        // Another navigation of this entity claims a peer only when it points at the peer's entity: a `via` name
        // that merely equals the peer's name, on a navigation to a third entity, claims nothing.
        var unclaimed = peers.Where(p => p.Inverse is not { Length: > 0 }
            && !_relationships.Any(other => !ReferenceEquals(other, rel)
                && string.Equals(other.Source.TypeName, rel.Source.TypeName, StringComparison.Ordinal)
                && string.Equals(other.Target.TypeName, p.Source.TypeName, StringComparison.Ordinal)
                && string.Equals(other.Inverse, p.Name, StringComparison.Ordinal))).ToList();
        return unclaimed.Count == 1 ? unclaimed[0] : null;
    }

    /// <summary>The navigations of the target that point back at the source entity: the candidates for <paramref name="rel"/>'s inverse.</summary>
    private List<Relationship> PeersOf(Relationship rel) =>
        _relationships
            .Where(r => !ReferenceEquals(r, rel)
                && string.Equals(r.Source.TypeName, rel.Target.TypeName, StringComparison.Ordinal)
                && string.Equals(r.Target.TypeName, rel.Source.TypeName, StringComparison.Ordinal))
            .ToList();

    private static bool IsCollectionEnd(Relationship rel) =>
        rel.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;

    /// <summary>The published requiredness of the navigation (<see cref="RelationshipContract.IsRequired"/>); the same
    /// fact computed from the relationship when no contracts were published (standalone use).</summary>
    private bool IsRequiredLink(Relationship rel) {
        var contracts = RelationshipContracts?.Contracts;
        return contracts is null
            ? rel.IsRequiredToOne()
            : contracts.Any(c => c.IsRequired
                && string.Equals(c.Name, rel.Name, StringComparison.Ordinal)
                && string.Equals(c.SourceEntityName, rel.Source.TypeName, StringComparison.Ordinal));
    }

    private static StorageDeleteBehavior DeleteBehaviorOf(bool principalOwnsDependent, bool required) =>
        principalOwnsDependent ? StorageDeleteBehavior.Cascade
        : required ? StorageDeleteBehavior.Restrict
        : StorageDeleteBehavior.ClientSetNull;

    /// <summary>
    /// The one dependent end of a one-to-one pair: the required side (DMREL006 allows at most one), else for an
    /// owned pair the part (the key goes where the cascade does), else the first declared.
    /// </summary>
    private Relationship DependentOfPair(Relationship a, Relationship b) {
        if (IsRequiredLink(a)) return a;
        if (IsRequiredLink(b)) return b;
        if (a.SourceOwnsTarget != b.SourceOwnsTarget) return a.SourceOwnsTarget ? b : a;
        return _relationships.IndexOf(a) <= _relationships.IndexOf(b) ? a : b;
    }

    /// <summary>
    /// The foreign key of <paramref name="rel"/>'s relationship, decided once from the published facts (L-15b): required
    /// when the dependent end's navigation is a required to-one; deleting an owner cascades to its owned parts, any other
    /// required link restricts, an optional link keeps ClientSetNull. A shape that cannot be decided (a many-to-many, or
    /// a pair whose two ends do not name each other) returns no behaviour and the generator keeps its old output.
    /// </summary>
    private (bool IsRequired, StorageDeleteBehavior? OnDelete, bool Configures) DecideForeignKey(Relationship rel, Relationship? inverse) {
        if (rel.Cardinality == RelationshipCardinality.ManyToMany)
            return (false, null, false);
        // No resolved inverse while the target still navigates back: EF's convention may pair them anyway, and a
        // second, explicit foreign key would be wrong. The same when the two ends do not name each other.
        if (inverse is null && PeersOf(rel).Count > 0)
            return (false, null, false);
        if (inverse is not null
            && (inverse.Cardinality == RelationshipCardinality.ManyToMany
                || (IsCollectionEnd(rel) && IsCollectionEnd(inverse))
                || !ReferenceEquals(ResolveInverse(inverse), rel)))
            return (false, null, false);

        if (IsCollectionEnd(rel)) {
            // The dependents hold the key; a collection end is never required, only the to-one end it pairs with can be.
            if (inverse is null)
                return (false, DeleteBehaviorOf(rel.SourceOwnsTarget, required: false), true);
            var required = IsRequiredLink(inverse);
            return (required, DeleteBehaviorOf(rel.SourceOwnsTarget, required), false);
        }

        if (inverse is null || IsCollectionEnd(inverse)) {
            // An owned single part with no back-navigation keeps its key on the owner, so cascading would delete the
            // owner with the part: it stays as it was (optional, ClientSetNull).
            var required = IsRequiredLink(rel);
            return (required, DeleteBehaviorOf(inverse?.SourceOwnsTarget ?? false, required), true);
        }

        var dependent = DependentOfPair(rel, inverse);
        var dependentRequired = IsRequiredLink(dependent);
        var principal = ReferenceEquals(dependent, rel) ? inverse : rel;
        return (dependentRequired, DeleteBehaviorOf(principal.SourceOwnsTarget, dependentRequired), ReferenceEquals(dependent, rel));
    }

    private Dictionary<string, (ValueRange? Range, bool Verified)> ComputeVerifiedRanges(Entity entity) =>
        VerifiedRanges.Compute(entity, action => ActionInvariants(action));

    private List<StorageForeignKey> BuildForeignKeys(Entity entity,
        AggregateEntity? agg,
        Dictionary<string, AggregateEntity>? aggLookup) {
        var fks = new List<StorageForeignKey>();
        if (agg is null || agg.IsRoot || agg.AggregateParentName is null)
            return fks;

        var parentKeyProperty = "Id";
        if (aggLookup is not null &&
            aggLookup.TryGetValue(agg.AggregateParentName, out _) &&
            _entityLookup.TryGetValue(agg.AggregateParentName, out var parentEntity)) {
            var parentMeta = StructureOf(parentEntity);
            if (parentMeta?.KeyPropertyName is not null)
                parentKeyProperty = parentMeta.KeyPropertyName;
            else {
                var unique = EffectiveProperties(parentEntity).FirstOrDefault(p =>
                    p.Constraints.Any(c => c is UniqueConstraint));
                parentKeyProperty = unique?.Name ?? "Id";
            }
        }

        var childPropertyName = agg.BackReferencePropertyName is not null
            ? DomainTypeMapping.ToPascalCase(agg.BackReferencePropertyName) + "Id"
            : DomainTypeMapping.ToPascalCase(agg.AggregateParentName) + "Id";

        fks.Add(new StorageForeignKey(
            childPropertyName,
            agg.AggregateParentName,
            parentKeyProperty));

        return fks;
    }

    private static List<StorageSubscriptionList> DetectSubscriptionLists(
        string entityName,
        List<StorageNavigation> collectionNavs,
        EffectTopology? topo) {
        var lists = new List<StorageSubscriptionList>();
        if (topo is null) return lists;

        var subsBySubscriber = topo.Subscriptions
            .Where(s => string.Equals(s.SubscriberEntity, entityName, StringComparison.Ordinal))
            .GroupBy(s => s.RelationshipName, StringComparer.Ordinal);

        foreach (var group in subsBySubscriber) {
            var nav = collectionNavs
                .FirstOrDefault(n => string.Equals(
                    n.PropertyName,
                    DomainTypeMapping.ToPascalCase(group.Key),
                    StringComparison.Ordinal));
            if (nav is null) continue;

            var events = group.Select(s => s.TargetStage).Distinct().ToList();
            lists.Add(new StorageSubscriptionList(
                DomainTypeMapping.ToPascalCase(group.Key), entityName, events));
        }

        return lists;
    }

    private bool HasRequiredEntityRef(Entity entity) {
        var required = StructureOf(entity)?.RequiredPropertyNames
            ?? EntityStructureFacts.ComputeRequiredPropertyNames(entity);
        if (EffectiveProperties(entity).Any(p => required.Contains(p.Name)
            && !p.Constraints.Any(c => c is DefaultValueConstraint)
            && _entityLookup.ContainsKey(p.Type.TypeName)))
            return true;
        // The same fact EntityStructureAnalyzer reads (L-15a): only a required to-one names an owner.
        if (_relationships.Any(r =>
            string.Equals(r.Source.TypeName, entity.Name, StringComparison.Ordinal) &&
            r.IsRequiredToOne() &&
            !string.Equals(r.Target.TypeName, entity.Name, StringComparison.Ordinal)))
            return true;
        return false;
    }
}