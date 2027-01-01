using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology.Effects;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.ContractFill;

/// <summary>
/// Projects a loaded <see cref="Domain"/> into an <see cref="ImportedContract"/> — the
/// poly-to-poly producer. A parent domain can use another loaded domain the same way it
/// uses Stripe: the contract carries only the published surface, never the child's
/// entities, stages, or relationships (no merge).
///
/// Projection rules (#418, spike #413 decisions 10, 13, 20, 21):
/// <list type="bullet">
/// <item><description>Only <c>public</c> members are exported. Unmarked members are absent.
/// A public action on an internal entity is not projected; analysis reports
/// <c>DMCON003</c> and refuses <c>Lower</c> (a matching allowance stores the fact,
/// and <c>Lower</c> still refuses).</description></item>
/// <item><description>A public entity contributes its name only
/// (<see cref="ImportedContract.Entities"/>): no properties, stages, or identity handle.</description></item>
/// <item><description>A public action becomes one <c>outbound operation</c> endpoint. Actions with
/// the same source name are one endpoint per signature, with a stable
/// <c>Name__PayloadType</c> suffix and the original name kept as
/// <see cref="ContractEndpoint.SourceName"/>. An entity action and same-named stage actions
/// are one action; the group is public when any occurrence is. A v1 endpoint has exactly one
/// payload parameter, so a public zero/multi-parameter action is skipped from the endpoint list
/// and still exported on <see cref="ImportedContract.EntitySurfaces"/> for direct calls.</description></item>
/// <item><description>Value types and enums are exported when a public signature reaches them,
/// transitively through exported value-type properties. An internal referenced type is skipped;
/// <c>DMCON002</c> already refuses that domain at <c>Lower</c>. This producer is not a gate: it
/// takes no analysis, so the product door (<c>Lower</c>/<c>Emit</c>) is what refuses.</description></item>
/// <item><description>Public action preconditions (<c>require</c> policies, and a stage action's
/// stage policies) travel on the endpoint. Those constraints are surface meaning and enter the
/// <see cref="ImportedContract.Fingerprint"/>; effects never do.</description></item>
/// </list>
/// </summary>
public sealed class InternalDomainProducer {
    /// <summary>Default version for producer-created contracts.</summary>
    public const string DefaultVersion = "v1";

    /// <summary>
    /// Fills a declared (possibly empty/partial) <c>contract internal</c> with the published
    /// surface of <paramref name="source"/> while preserving the hand-authored body. The
    /// declared contract's identity (name, source kind/identifier, version) is kept; only
    /// its <see cref="ImportedContract.Types"/>, <see cref="ImportedContract.Enums"/>,
    /// <see cref="ImportedContract.Entities"/>, <see cref="ImportedContract.EntityKeys"/>, and
    /// <see cref="ImportedContract.Endpoints"/>
    /// are grown. Hand-authored members win by name — the producer fills gaps, it never
    /// duplicates an authored entry. Duplicate names that result from a genuine clash (e.g. a
    /// parent value type with the same name) are left for <c>ContractIntegrationAnalyzer</c>
    /// to reject, per the shared clash/leak rules.
    /// </summary>
    public ImportedContract Fill(ImportedContract declared, Domain source) {
        ArgumentNullException.ThrowIfNull(declared);
        var produced = ProduceFamily(source);

        return declared with {
            Id = declared.Id,
            StoreVendor = declared.StoreVendor ?? produced.StoreVendor,
            Types = MergeUniqueBy(declared.Types, produced.Types, static t => t.Name),
            Enums = MergeUniqueBy(declared.Enums, produced.Enums, static e => e.Name),
            Entities = MergeUniqueBy(declared.Entities, produced.Entities, static n => n),
            EntityKeys = MergeUniqueBy(declared.EntityKeys, produced.EntityKeys, static k => k.Entity),
            EntitySurfaces = MergeUniqueBy(declared.EntitySurfaces, produced.EntitySurfaces, static s => s.Entity),
            NamedTypes = MergeUniqueBy(declared.NamedTypes, produced.NamedTypes, static n => n.Name),
            Endpoints = MergeUniqueBy(declared.Endpoints, produced.Endpoints, static e => e.Name)
        };
    }

    private static IReadOnlyList<T> MergeUniqueBy<T>(
        IReadOnlyList<T> declared,
        IReadOnlyList<T> produced,
        Func<T, string> nameOf) {
        var names = declared.Select(nameOf).ToHashSet(StringComparer.Ordinal);
        return [.. declared, .. produced.Where(p => names.Add(nameOf(p)))];
    }

    /// <summary>
    /// Projects the external surface of <paramref name="source"/>: only <c>public</c> declarations.
    /// </summary>
    public ImportedContract Produce(Domain source) => ProduceAt(source, Visibility.Public);

    /// <summary>
    /// Projects the family surface of <paramref name="source"/>: <c>internal</c> and <c>public</c>
    /// declarations. A workspace sibling or a <c>contract internal</c> source uses this surface.
    /// </summary>
    public ImportedContract ProduceFamily(Domain source) => ProduceAt(source, Visibility.Internal);

    private ImportedContract ProduceAt(Domain source, Visibility boundary) {
        ArgumentNullException.ThrowIfNull(source);

        var endpoints = ProjectEndpoints(source, boundary);
        var entityKeys = CollectEntityKeys(source, boundary);
        var rawEntitySurfaces = CollectEntitySurfaces(source, boundary);
        var (types, enums, namedTypes) = CollectSurfaceTypes(source, boundary, endpoints, entityKeys, rawEntitySurfaces);
        var owned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in types)
            owned.Add(type.Name);
        foreach (var enumType in enums)
            owned.Add(enumType.Name);
        foreach (var namedType in namedTypes)
            owned.Add(namedType.Name);
        foreach (var key in entityKeys)
            owned.Add(key.ReferenceTypeName);
        bool Owned(string? typeName) =>
            typeName is null || ContractValueShape.IsBuiltInClrType(typeName) || owned.Contains(typeName);
        var entitySurfaces = rawEntitySurfaces
            .Select(surface => surface with {
                Actions = [.. surface.Actions.Where(action =>
                    Owned(action.ResultType) && action.Parameters.All(parameter => Owned(parameter.TypeName)))],
                Fields = [.. surface.Fields.Where(field => Owned(field.TypeName))],
            })
            .ToList();
        var entities = source.Types.OfType<Entity>()
            .Where(e => e.Actor is null && e.Visibility >= boundary)
            .Select(e => e.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        return new ImportedContract(
            ContractNameFrom(source.Name),
            ContractSourceKind.InternalDomain,
            source.Name,
            DefaultVersion,
            endpoints) {
            Types = types,
            Enums = enums,
            NamedTypes = namedTypes,
            Entities = entities,
            EntityKeys = entityKeys,
            EntitySurfaces = entitySurfaces,
            StoreVendor = CommitBoundaryFacts.VendorOf(source)
        };
    }

    private static string ContractNameFrom(string domainName) {
        if (string.IsNullOrWhiteSpace(domainName))
            throw new ArgumentException("Source domain name must be non-empty.", nameof(domainName));
        return char.ToUpperInvariant(domainName[0]) + domainName[1..];
    }

    private static IReadOnlyList<ContractEndpoint> ProjectEndpoints(Domain source, Visibility boundary) {
        var endpoints = new List<ContractEndpoint>();
        foreach (var entity in source.Types.OfType<Entity>()) {
            if (entity.Actor is not null || entity.Visibility < boundary)
                continue;

            var groups = ActionGroups(entity)
                .Where(group => group.Any(o => o.Action.Visibility >= boundary))
                .ToList();
            var exportedNameCounts = groups
                .GroupBy(group => group[0].Action.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

            foreach (var group in groups) {
                var publicOccurrences = group
                    .Where(o => o.Action.Visibility >= boundary)
                    .ToList();
                var representative = group.FirstOrDefault(o => o.Stage is null)?.Action
                    ?? publicOccurrences[0].Action;

                // v1 endpoints are entry-shaped: zero/multi-parameter public actions are still
                // exported on EntitySurfaces for direct calls but are skipped from the endpoint list.
                if (representative.Parameters.Count != 1)
                    continue;

                var payloadType = ContractTypeName(representative.Parameters[0].Type);
                var name = exportedNameCounts[representative.Name] == 1
                    ? representative.Name
                    : $"{representative.Name}__{payloadType}";

                var preconditions = publicOccurrences
                    .SelectMany(o => ExportPreconditions(o.Action, entity, o.Stage))
                    .GroupBy(p => (p.Name, Expression: StructuralExpressionPrinter.PrintExpression(p.Expression)))
                    .Select(g => g.First())
                    .OrderBy(p => p.Name, StringComparer.Ordinal)
                    .ToList();

                endpoints.Add(new ContractEndpoint(
                    name,
                    ContractEndpointKind.Operation,
                    ContractEndpointDirection.Outbound,
                    new DomainTypeReference(payloadType)) {
                    SourceName = representative.Name,
                    Preconditions = preconditions,
                    IsReadOnlyQuery = publicOccurrences.All(o => ReadOnlyEffectClassifier.IsReadOnly(o.Action.Effects)),
                    TargetEntity = entity.Name,
                    ParameterName = representative.Parameters[0].Name,
                    ResultType = representative.Result.Members.Count > 0
                        ? new DomainTypeReference(ContractTypeName(representative.Result.Members[0].Type))
                        : null,
                });
            }
        }

        FailOnDuplicateEndpointNames(endpoints);
        return endpoints;
    }

    /// <summary>
    /// Groups one entity's actions by <c>(name, parameter signature)</c>. An entity action and
    /// its same-named stage shells share a key (the shell copies the parameters), so they are
    /// one action; a stale shell with different parameters behaves like an overload.
    /// </summary>
    private static IEnumerable<List<ActionOccurrence>> ActionGroups(Entity entity) {
        var order = new List<(string Name, string Signature)>();
        var groups = new Dictionary<(string Name, string Signature), List<ActionOccurrence>>();

        void Add(Action action, Stage? stage) {
            var key = (action.Name, Signature(action));
            if (!groups.TryGetValue(key, out var occurrences)) {
                occurrences = [];
                groups[key] = occurrences;
                order.Add(key);
            }
            occurrences.Add(new ActionOccurrence(action, stage));
        }

        foreach (var action in entity.Actions)
            Add(action, stage: null);
        foreach (var stage in entity.Stages) {
            foreach (var action in stage.Actions)
                Add(action, stage);
        }

        return order.Select(key => groups[key]);
    }

    private static string Signature(Action action) =>
        string.Join(",", action.Parameters.Select(p => p.Type.TypeName));

    /// <summary>
    /// The endpoint's public precondition set. <see cref="EffectInvariantAnalyzer.CollectPreconditions"/>
    /// is the action's positive policies plus its stage's (it drops <c>not_*</c> markers; the analysis
    /// environment is narrowed through <c>PolicyGuardFacts.Guards</c>, not this list); a
    /// <c>require not Positive</c> gate is still runtime surface, so the export set adds the action's
    /// negated policies back. Dedupe is by name plus canonical printed
    /// expression (never record equality: a node's <c>Id</c> participates, and each
    /// <c>require not</c> allocates a fresh <c>Not</c>).
    /// </summary>
    private static IEnumerable<Policy> ExportPreconditions(Action action, Entity entity, Stage? stage) =>
        EffectInvariantAnalyzer.CollectPreconditions(action, entity, stage)
            .Concat(action.Policies.Where(PolicyNegation.IsMarker));

    /// <summary>
    /// Direct-call surface of every public entity: its public action groups (same representative
    /// rule as endpoints, including zero/multi-parameter actions), effective scalar fields, and
    /// entity-level policy names.
    /// </summary>
    private static IReadOnlyList<ContractEntitySurface> CollectEntitySurfaces(Domain source, Visibility boundary) {
        var surfaces = new List<ContractEntitySurface>();
        foreach (var entity in source.Types.OfType<Entity>()
            .Where(e => e.Actor is null && e.Visibility >= boundary)
            .OrderBy(e => e.Name, StringComparer.Ordinal)) {
            var actions = new List<ContractEntityAction>();
            foreach (var group in ActionGroups(entity)
                .Where(group => group.Any(o => o.Action.Visibility >= boundary))) {
                var publicOccurrences = group
                    .Where(o => o.Action.Visibility >= boundary)
                    .ToList();
                var representative = group.FirstOrDefault(o => o.Stage is null)?.Action
                    ?? publicOccurrences[0].Action;
                var preconditions = publicOccurrences
                    .SelectMany(o => ExportPreconditions(o.Action, entity, o.Stage))
                    .GroupBy(p => (p.Name, Expression: StructuralExpressionPrinter.PrintExpression(p.Expression)))
                    .Select(g => g.First())
                    .OrderBy(p => p.Name, StringComparer.Ordinal)
                    .ThenBy(p => StructuralExpressionPrinter.PrintExpression(p.Expression), StringComparer.Ordinal)
                    .ToList();
                var transitionTargets = publicOccurrences
                    .SelectMany(o => TransitionTargets(o.Action.Effects))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(stage => stage, StringComparer.Ordinal)
                    .ToList();
                actions.Add(new ContractEntityAction(
                    representative.Name,
                    representative.Parameters
                        .Select(p => new ContractActionParameter(p.Name, ContractTypeName(p.Type)))
                        .ToList(),
                    representative.Result.Members.Count > 0
                        ? ContractTypeName(representative.Result.Members[0].Type)
                        : null,
                    publicOccurrences.All(o => ReadOnlyEffectClassifier.IsReadOnly(o.Action.Effects)),
                    preconditions) {
                    TransitionTargets = transitionTargets,
                    UsesActor = publicOccurrences.Any(occurrence => OccurrenceUsesActor(source, entity, occurrence)),
                });
            }

            var fields = DirectRelationshipFacts.GetProperties(source, entity, analysis: null)
                .Select(p => new ContractEntityField(p.Name, p.Type.TypeName) {
                    IsOptional = p.Constraints.Any(constraint => constraint is OptionalConstraint),
                    Field = ContractFieldProjection.Project(ContractNameFrom(source.Name), entity.Name, p.Name, p),
                })
                .ToList();
            var policies = entity.Policies
                .Where(p => !p.IsInlineGuard)
                .Select(p => p.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
            var stagePolicies = entity.Stages
                .Where(stage => stage.Policies.Count > 0)
                .OrderBy(stage => stage.Name, StringComparer.Ordinal)
                .ToDictionary(
                    stage => stage.Name,
                    stage => (IReadOnlyList<Policy>)[.. stage.Policies],
                    StringComparer.Ordinal);
            surfaces.Add(new ContractEntitySurface(entity.Name, actions, fields, policies) {
                Stages = [.. entity.Stages.Select(stage => stage.Name)],
                InitialStage = entity.InitialStage?.Name,
                StagePolicies = stagePolicies,
            });
        }
        return surfaces;
    }

    private static bool OccurrenceUsesActor(Domain domain, Entity entity, ActionOccurrence occurrence) {
        var actorPolicies = new HashSet<string>(StringComparer.Ordinal);
        bool changed;
        do {
            changed = false;
            foreach (var policy in entity.Policies) {
                if (actorPolicies.Contains(policy.Name))
                    continue;
                if (ExpressionUsesActor(policy.Expression, actorPolicies)) {
                    actorPolicies.Add(policy.Name);
                    changed = true;
                }
            }
        } while (changed);
        foreach (var policy in occurrence.Action.Policies) {
            if (PolicyUsesActor(policy, actorPolicies))
                return true;
        }
        if (occurrence.Stage is { } stage) {
            foreach (var policy in stage.Policies) {
                if (PolicyUsesActor(policy, actorPolicies))
                    return true;
            }
            foreach (var stageAction in stage.Actions.Where(candidate =>
                         string.Equals(candidate.Name, occurrence.Action.Name, StringComparison.Ordinal))) {
                foreach (var policy in stageAction.Policies) {
                    if (PolicyUsesActor(policy, actorPolicies))
                        return true;
                }
                if (EffectsUseActor(stageAction.Effects, actorPolicies))
                    return true;
            }
        }
        return EffectsUseActor(occurrence.Action.Effects, actorPolicies);
    }

    private static bool PolicyUsesActor(Policy policy, HashSet<string> actorPolicies) =>
        ExpressionUsesActor(policy.Expression, actorPolicies)
        || policy.Expression is Poly.DomainModeling.Ontology.QualifiedPolicyReference
        || policy.Expression is Poly.DomainModeling.Ontology.Not {
            Operand: Poly.DomainModeling.Ontology.QualifiedPolicyReference
        };

    private static bool ExpressionUsesActor(
        Poly.DomainModeling.Ontology.DomainExpression expression, HashSet<string> actorPolicies) {
        if (expression is Poly.DomainModeling.Ontology.QualifiedPolicyReference)
            return true;
        if (ActorExpressionFacts.ContainsActorNode(expression))
            return true;
        if (expression is Poly.DomainModeling.Ontology.PropertyAccess property
            && actorPolicies.Contains(property.Name))
            return true;
        foreach (var child in expression.Children.OfType<Poly.DomainModeling.Ontology.DomainExpression>()) {
            if (ExpressionUsesActor(child, actorPolicies))
                return true;
        }
        return false;
    }

    private static bool EffectsUseActor(
        IEnumerable<Effect> effects, HashSet<string> actorPolicies) {
        foreach (var effect in effects) {
            if (NodeUsesActor(effect, actorPolicies))
                return true;
        }
        return false;
    }

    private static bool NodeUsesActor(Poly.AbstractSyntax.Node node, HashSet<string> actorPolicies) {
        if (node is Poly.DomainModeling.Ontology.DomainExpression expression
            && ExpressionUsesActor(expression, actorPolicies))
            return true;
        foreach (var child in node.Children) {
            if (child is not null && NodeUsesActor(child, actorPolicies))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Key schemas of the public entities that declare <c>key(...)</c>. A keyless public entity
    /// stays in <see cref="ImportedContract.Entities"/> by name only and exposes no
    /// <c>&lt;Entity&gt;Ref</c> payload type: a key-based reference with no key is refused.
    /// </summary>
    private static IReadOnlyList<ContractEntityKey> CollectEntityKeys(Domain source, Visibility boundary) {
        var keys = new List<ContractEntityKey>();
        foreach (var entity in source.Types.OfType<Entity>()
            .Where(e => e.Actor is null && e.Visibility >= boundary)
            .OrderBy(e => e.Name, StringComparer.Ordinal)) {
            if (entity.KeyProperties.Count == 0)
                continue;
            var fields = new List<ContractKeyField>();
            foreach (var key in entity.KeyProperties) {
                if (!DirectRelationshipFacts.TryGetProperty(source, entity, key, null, out var property))
                    throw new InvalidOperationException(
                        $"Cannot project public entity '{entity.Name}': key member '{key}' is not a property.");
                var length = property.Constraints.OfType<LengthConstraint>().FirstOrDefault();
                fields.Add(new ContractKeyField(key, property.Type.TypeName) {
                    MinLength = length?.MinLength,
                    MaxLength = length is { MaxLength: < int.MaxValue } ? length.MaxLength : null,
                });
            }
            keys.Add(new ContractEntityKey(entity.Name, fields));
        }
        return keys;
    }

    /// <summary>
    /// Walks the surface from the endpoint payloads and exported key schemas through exported
    /// value-type properties. A value type is exported only when it is public; a public enum is
    /// exported always, and an unmarked enum whenever the surface reaches it. Primitives and
    /// contract ACL types stay name-only references (the ACL type belongs to its contract).
    /// </summary>
    private static (IReadOnlyList<ValueType> Types, IReadOnlyList<EnumType> Enums, IReadOnlyList<ContractNamedType> NamedTypes) CollectSurfaceTypes(
        Domain source,
        Visibility boundary,
        IReadOnlyList<ContractEndpoint> endpoints,
        IReadOnlyList<ContractEntityKey> entityKeys,
        IReadOnlyList<ContractEntitySurface> entitySurfaces) {
        var publicValueTypes = source.Types.OfType<ValueType>()
            .Where(t => t.Visibility >= boundary)
            .ToDictionary(t => t.Name, StringComparer.Ordinal);
        var enumTypes = source.Types.OfType<EnumType>()
            .ToDictionary(t => t.Name, StringComparer.Ordinal);
        var publicNamedTypes = source.Types.OfType<NamedConstrainedType>()
            .Where(t => t.Visibility >= boundary)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        var types = new Dictionary<string, ValueType>(StringComparer.Ordinal);
        var enums = new Dictionary<string, EnumType>(StringComparer.Ordinal);
        var namedTypes = publicNamedTypes
            .Select(named => {
                var (baseTypeName, constraints) = DomainTypeReferenceResolver.EffectiveNamedType(source, named);
                var representative = new Property(named.Name, new DomainTypeReference(baseTypeName), constraints);
                return new ContractNamedType(
                    named.Name,
                    baseTypeName,
                    ContractFieldProjection.ProjectNamedType(ContractNameFrom(source.Name), named.Name, representative));
            })
            .ToList();
        // A public enum is exported even when no public signature reaches it. An unmarked
        // enum stays internal unless a public signature reaches it (walked below).
        foreach (var (name, enumType) in enumTypes) {
            if (enumType.Visibility >= boundary)
                enums[name] = enumType;
        }
        var pending = new Queue<string>(endpoints.Select(e => e.PayloadType.TypeName)
            .Concat(endpoints.Where(e => e.ResultType is not null).Select(e => e.ResultType!.TypeName))
            .Concat(entityKeys.SelectMany(entityKey => entityKey.KeyFields.Select(field => field.TypeName)))
            .Concat(namedTypes.Select(named => named.BaseTypeName))
            .Concat(entitySurfaces.SelectMany(surface =>
                surface.Fields.Select(field => field.TypeName)
                    .Concat(surface.Actions.SelectMany(action =>
                        action.Parameters.Select(parameter => parameter.TypeName)
                            .Concat(action.ResultType is not null ? [action.ResultType] : []))))));
        var seen = new HashSet<string>(StringComparer.Ordinal);

        while (pending.Count > 0) {
            var name = pending.Dequeue();
            if (!seen.Add(name))
                continue;

            if (publicValueTypes.TryGetValue(name, out var valueType)) {
                types[name] = valueType;
                foreach (var property in valueType.Properties)
                    pending.Enqueue(property.Type.TypeName);
            }
            else if (enumTypes.TryGetValue(name, out var enumType)
                && (enumType.Visibility == Visibility.Private || enumType.Visibility >= boundary)) {
                enums[name] = enumType;
            }
        }

        return (
            types.Values.OrderBy(t => t.Name, StringComparer.Ordinal).ToList(),
            enums.Values.OrderBy(e => e.Name, StringComparer.Ordinal).ToList(),
            namedTypes);
    }

    private static string ContractTypeName(DomainTypeReference type) =>
        type.NamedType ?? type.TypeName;

    private static void FailOnDuplicateEndpointNames(IReadOnlyList<ContractEndpoint> endpoints) {
        var duplicate = endpoints
            .GroupBy(e => e.Name, StringComparer.Ordinal)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) {
            throw new InvalidOperationException(
                $"Cannot project the public surface: endpoint name '{duplicate.Key}' is produced " +
                "by more than one public action. Endpoints are bare names; only same-entity " +
                "overload signatures get a suffix.");
        }
    }

    private static IEnumerable<string> TransitionTargets(IReadOnlyList<Effect> effects) {
        foreach (var effect in effects) {
            switch (effect) {
                case StageTransitionEffect transition:
                    yield return transition.TargetStage.StageName;
                    break;
                case ConditionalEffect conditional:
                    foreach (var target in TransitionTargets(conditional.ThenEffects))
                        yield return target;
                    if (conditional.ElseEffects is not null)
                        foreach (var target in TransitionTargets(conditional.ElseEffects))
                            yield return target;
                    break;
                case CompositeEffect composite:
                    foreach (var target in TransitionTargets(composite.Effects))
                        yield return target;
                    break;
                case ForEachEffect forEach:
                    foreach (var target in TransitionTargets(forEach.Body))
                        yield return target;
                    break;
            }
        }
    }

    private sealed record ActionOccurrence(Action Action, Stage? Stage);
}