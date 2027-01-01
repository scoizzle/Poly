using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Extensions.Storage;
using Poly.Interpretation;

using SN = Poly.AbstractSyntax.Nodes;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (Subscriptions) — subscriber-only subscription handler methods on the
// consumer entity's *Actions class: tracked-row set-based fast path or row-wise ordered fallback.
public sealed partial class MinimalApiGenerator {
    private sealed record SubscriptionCarriedField(
        string Name,
        string TypeName,
        bool IsOptional,
        bool IsEnum,
        Node TypeNode);

    private readonly Dictionary<string, IReadOnlyList<SubscriptionPlanEntry>> _subscriptionPlanEntriesByEntity =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _subscriptionStemsByEntity =
        new(StringComparer.Ordinal);

    private sealed record SameDomainSubscriptionDrainPlan(
        IReadOnlyList<Entity> Consumers,
        IReadOnlyList<Entity> Targets);

    /// <summary>Consumer rows whose in-process subscription handlers, fired by the stages
    /// <paramref name="moves"/> can reach, record created children for the handler to drain.</summary>
    private SameDomainSubscriptionDrainPlan? SameDomainSubscriptionDrains(StageMoves moves) {
        var entries = _analysis.GetMetadata<DomainSubscriptionPlanMetadata>(_domain)?.Entries ?? [];
        var consumers = new List<Entity>();
        var targets = new List<Entity>();
        foreach (var entry in entries) {
            if (!string.Equals(entry.ConsumerDomainName, _domain.Name, StringComparison.Ordinal)
                || !string.Equals(entry.ProducerDomainName, _domain.Name, StringComparison.Ordinal)
                || entry.ObservableKind != SubscriptionObservableKind.Stage
                || !moves.Stages.Contains((entry.ProducerEntityName, entry.ObservableName)))
                continue;
            var consumer = FindEntity(entry.ConsumerEntityName);
            if (consumer is null)
                continue;
            var binders = new Dictionary<string, string>(StringComparer.Ordinal) {
                [entry.RelationshipName] = entry.ProducerEntityName,
            };
            if (entry.PeerBinding is { Length: > 0 } peerBinding)
                binders[peerBinding] = entry.ProducerEntityName;
            var captured = CapturedCreatedTargets(consumer, entry.Effects, binders);
            if (captured.Count == 0)
                continue;
            if (!consumers.Contains(consumer))
                consumers.Add(consumer);
            foreach (var capturedTarget in captured)
                if (!targets.Contains(capturedTarget))
                    targets.Add(capturedTarget);
        }
        return consumers.Count == 0 ? null : new SameDomainSubscriptionDrainPlan(consumers, targets);
    }

    private IReadOnlyList<SubscriptionPlanEntry> SubscriptionPlanEntriesFor(Entity entity) {
        if (_subscriptionPlanEntriesByEntity.TryGetValue(entity.Name, out var cached))
            return cached;
        IReadOnlyList<SubscriptionPlanEntry> entries = _analysis.GetMetadata<DomainSubscriptionPlanMetadata>(_domain)?.Entries
            .Where(entry =>
                string.Equals(entry.ConsumerDomainName, _domain.Name, StringComparison.Ordinal)
                && string.Equals(entry.ConsumerEntityName, entity.Name, StringComparison.Ordinal)
                && DomainModuleLowering.SubscriptionPlanEntryLowerable(_domain, entry)
                // A workspace keeps same-domain stage subscriptions on the existing in-process
                // notification path; no host subscription adapter or duplicate public handler exists.
                && !(DomainAccess.WorkspaceDomainApi(_domain)
                    && string.Equals(entry.ProducerDomainName, _domain.Name, StringComparison.Ordinal)))
            .ToList() ?? [];
        _subscriptionPlanEntriesByEntity[entity.Name] = entries;
        return entries;
    }

    /// <summary>
    /// The collision-safe apply stems for every subscription plan entry of <paramref name="entity"/>,
    /// allocated once per generator (one compilation) instead of once per action group or entry.
    /// </summary>
    private IReadOnlyDictionary<string, string> SubscriptionStemsFor(Entity entity) {
        if (_subscriptionStemsByEntity.TryGetValue(entity.Name, out var cached))
            return cached;
        var allEntries = _analysis.GetMetadata<DomainSubscriptionPlanMetadata>(_domain)?.Entries ?? [];
        var stems = SubscriptionHookFacts.AllocateStems(entity, _domain, allEntries);
        _subscriptionStemsByEntity[entity.Name] = stems;
        return stems;
    }

    private string ApplyMethodName(Entity entity, SubscriptionPlanEntry entry) =>
        "Apply" + SubscriptionStemsFor(entity)[entry.SubscriptionId];

    private string ConsumerActionMethodName(Entity entity, SubscriptionPlanEntry entry) =>
        "Apply" + SubscriptionStemsFor(entity)[entry.SubscriptionId] + "Async";

    private SubscriptionCarriedField ResolveSubscriptionCarriedField(SubscriptionPlanEntry entry, string name) {
        if (string.Equals(entry.ProducerDomainName, _domain.Name, StringComparison.Ordinal)) {
            var producer = FindEntity(entry.ProducerEntityName);
            if (producer is not null && TryGetEffectiveProperty(producer, name, out var property)) {
                var optional = property.Constraints.OfType<OptionalConstraint>().Any();
                var isEnum = _enumLookup.ContainsKey(property.Type.TypeName);
                return new SubscriptionCarriedField(
                    property.Name,
                    property.Type.TypeName,
                    optional,
                    isEnum,
                    HookFieldTypeNode(property.Type.TypeName, optional));
            }
        }
        foreach (var contract in _domain.ImportedContracts) {
            if (entry.ProducerContractName is { Length: > 0 } wanted
                && !string.Equals(contract.Name, wanted, StringComparison.Ordinal)
                && !string.Equals(contract.SourceIdentifier, wanted, StringComparison.Ordinal))
                continue;
            var surface = contract.EntitySurfaces.FirstOrDefault(candidate =>
                string.Equals(candidate.Entity, entry.ProducerEntityName, StringComparison.Ordinal));
            var field = surface?.Fields.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, name, StringComparison.Ordinal));
            if (field is null)
                continue;
            return new SubscriptionCarriedField(
                field.Name,
                field.TypeName,
                field.IsOptional,
                _enumLookup.ContainsKey(field.TypeName),
                HookFieldTypeNode(field.TypeName, field.IsOptional));
        }
        throw new InvalidOperationException(
            $"Subscription '{entry.SubscriptionId}' carried field '{name}' on '{entry.ProducerDomainName}.{entry.ProducerEntityName}' "
            + "does not resolve to a producer property or imported contract field.");
    }

    private Node HookFieldTypeNode(string typeName, bool optional) {
        var baseType = HandlerParameterType(typeName);
        return optional ? new OptionalTypeReference(baseType) : baseType;
    }

    private IReadOnlyList<SubscriptionCarriedField> SubscriptionCarriedFields(SubscriptionPlanEntry entry) {
        var result = new List<SubscriptionCarriedField>(entry.CarriedFields.Count);
        for (var index = 0; index < entry.CarriedFields.Count; index++) {
            result.Add(ResolveSubscriptionCarriedField(entry, entry.CarriedFields[index]));
        }
        return result;
    }

    private List<Node> SubscriptionApplyArguments(
        Entity entity,
        string applyMethodName,
        IReadOnlyList<SubscriptionCarriedField> fields,
        IReadOnlyDictionary<string, ContractDependency> dependencies,
        IReadOnlyDictionary<string, Node> seamArguments) {
        // Use parameter names actually emitted on the entity method (carried0..).
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < fields.Count; index++)
            names.Add(SubscriptionHookFacts.CarriedParameterName(index));
        var module = ModuleMethod(entity, applyMethodName);
        if (module?.Parameters is { Count: > 0 } parameters) {
            var arguments = new List<Node>();
            foreach (var parameter in parameters) {
                if (names.Contains(parameter.Name)) {
                    arguments.Add(new Variable(parameter.Name));
                    continue;
                }
                if (string.Equals(parameter.Name, "db", StringComparison.Ordinal)
                    || IsStoragePortType(parameter.TypeReference)) {
                    arguments.Add(Db);
                    continue;
                }
                if (ContractInterfaceName(parameter.TypeReference) is { } interfaceName
                    && dependencies.TryGetValue(interfaceName, out var dependency)) {
                    arguments.Add(new Variable(dependency.FieldName));
                    continue;
                }
                if (seamArguments.TryGetValue(parameter.Name, out var seamArgument)) {
                    arguments.Add(seamArgument);
                    continue;
                }
                RefuseUnsupportedHandlerParameter(entity, applyMethodName, parameter.Name);
                return [];
            }
            return arguments;
        }
        return [.. fields.Select((_, index) => (Node)new Variable(SubscriptionHookFacts.CarriedParameterName(index)))];
    }

    private static bool EffectsAreReadOnly(IEnumerable<Effect> effects) => effects.All(EffectIsReadOnly);

    private static bool EffectIsReadOnly(Effect effect) => effect switch {
        ConditionalEffect conditional => EffectsAreReadOnly(conditional.ThenEffects)
            && EffectsAreReadOnly(conditional.ElseEffects ?? []),
        CompositeEffect composite => EffectsAreReadOnly(composite.Effects),
        ForEachEffect loop => EffectsAreReadOnly(loop.Body),
        _ => false,
    };

    private Node? ProducerKeyEquals(Property keyProperty, Node keyValue, Node aggregateId) {
        var clr = StorageTypeName(keyProperty.Type.TypeName);
        if (clr is "string" or "byte[]")
            return new Equal(keyValue, aggregateId);
        var parsed = clr switch {
            "long" => new Invoke(new Member(new TypeReference("System.Int64"), "Parse"), aggregateId, InvariantCulture()),
            "int" => new Invoke(new Member(new TypeReference("System.Int32"), "Parse"), aggregateId, InvariantCulture()),
            "short" => new Invoke(new Member(new TypeReference("System.Int16"), "Parse"), aggregateId, InvariantCulture()),
            "decimal" => new Invoke(new Member(new TypeReference("System.Decimal"), "Parse"), aggregateId, InvariantCulture()),
            "double" => new Invoke(new Member(new TypeReference("System.Double"), "Parse"), aggregateId, InvariantCulture()),
            "float" => new Invoke(new Member(new TypeReference("System.Single"), "Parse"), aggregateId, InvariantCulture()),
            "byte" => new Invoke(new Member(new TypeReference("System.Byte"), "Parse"), aggregateId, InvariantCulture()),
            _ => null,
        };
        if (parsed is not null)
            return new Equal(keyValue, parsed);
        var text = new Invoke(new Member(new TypeReference("System.Convert"), "ToString"), keyValue, InvariantCulture());
        return new Equal(
            new SN.Coalesce(text, new Constant("")),
            new SN.Coalesce(aggregateId, new Constant("")));
    }

    private Node? SubscriptionReceiverPredicate(
        Entity entity, SubscriptionPlanEntry entry, Node row, Node aggregateId) {
        // An empty producer key never matches a receiver row, including a nullable receiver key
        // (null stays unmatched) and an authored empty-string key column.
        var nonEmptyAggregate = new SN.And(
            new NotEqual(aggregateId, new Constant(null!)),
            new NotEqual(aggregateId, new Constant("")));
        if (entry.ReceiverKeyPropertyName is { Length: > 0 } receiverKey) {
            var receiverProperty = DirectRelationshipFacts.TryGetProperty(_domain, entity, receiverKey, _analysis, out var found)
                ? found
                : null;
            var receiverValue = receiverProperty is null
                ? (Node)new Member(row, receiverKey)
                : PropertyValueRead(receiverProperty, row);
            return new SN.And(nonEmptyAggregate, new Equal(receiverValue, aggregateId));
        }
        var navigation = entity.Navigations.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, entry.RelationshipName, StringComparison.Ordinal));
        if (navigation is null)
            return null;
        var producer = FindEntity(entry.ProducerEntityName);
        var keyName = entry.ProducerKeyPropertyName is { Length: > 0 } name ? name : "Id";
        if (producer is null || !TryGetEffectiveProperty(producer, keyName, out var keyProperty))
            return null;
        var navigationName = DomainTypeMapping.ToPascalCase(navigation.Name);
        var navigationMember = new Member(row, navigationName);
        Node? KeyMatch(Node targetSubject) =>
            ProducerKeyEquals(keyProperty, PropertyValueRead(keyProperty, targetSubject), aggregateId);
        if (navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany) {
            var match = KeyMatch(new Variable("t"));
            return match is null
                ? null
                : new SN.And(nonEmptyAggregate,
                    new Invoke(new Member(navigationMember, "Any"), new Lambda([new Parameter("t")], match)));
        }
        var singularMatch = KeyMatch(navigationMember);
        return singularMatch is null
            ? null
            : new SN.And(nonEmptyAggregate,
                new SN.And(new NotEqual(navigationMember, new Constant(null!)), singularMatch));
    }

    private static string? SubscriptionPeerFieldName(SubscriptionPlanEntry entry, DomainExpression expression) {
        if (expression is RelationshipNavigation navigation
            && navigation.TargetProperty is PropertyAccess leaf
            && (string.Equals(navigation.RelationshipName, entry.PeerBinding, StringComparison.Ordinal)
                || string.Equals(navigation.RelationshipName, entry.RelationshipName, StringComparison.Ordinal)))
            return leaf.Name;
        if (expression is MemberAccess member) {
            var root = PeerRootName(member.Target);
            if (root is not null
                && (string.Equals(root, entry.PeerBinding, StringComparison.Ordinal)
                    || string.Equals(root, entry.RelationshipName, StringComparison.Ordinal)))
                return member.MemberName;
        }
        return null;
    }

    private static string? PeerRootName(DomainExpression expression) => expression switch {
        PropertyAccess property => property.Name,
        ParameterAccess parameter => parameter.Name,
        MemberAccess member => PeerRootName(member.Target),
        _ => null,
    };

    private bool TryCollectSubscriptionBulkAssignments(
        Entity entity,
        StorageEntity store,
        SubscriptionPlanEntry entry,
        IReadOnlyList<SubscriptionCarriedField> fields,
        out List<BulkAssignment> assignments) {
        var collected = new List<BulkAssignment>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (entry.Effects.Count == 0 || !Collect(entry.Effects)) {
            assignments = [];
            return false;
        }
        assignments = collected;
        return true;

        bool Collect(IReadOnlyList<Effect> current) {
            foreach (var effect in current) {
                switch (effect) {
                    case CompositeEffect composite:
                        if (!Collect(composite.Effects))
                            return false;
                        break;
                    case AssignEffect assign:
                        if (assign.Target is not PropertyAccess target)
                            return false;
                        if (!TryGetEffectiveProperty(entity, target.Name, out var property)) {
                            var match = GetEffectiveProperties(entity).FirstOrDefault(candidate =>
                                string.Equals(candidate.Name, target.Name, StringComparison.OrdinalIgnoreCase));
                            if (match is null)
                                return false;
                            property = match;
                        }
                        if (!seen.Add(property.Name))
                            return false;
                        if (property.Constraints.OfType<UniqueConstraint>().Any()
                            || property.Constraints.Any(constraint => constraint is
                                RangeConstraint
                                or LengthConstraint
                                or PatternConstraint
                                or EqualityConstraint))
                            return false;
                        var column = store.Columns.FirstOrDefault(candidate =>
                            ReferenceEquals(candidate.Source, property)
                            || string.Equals(candidate.Source.Name, property.Name, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(candidate.Name, property.Name, StringComparison.OrdinalIgnoreCase));
                        if (column is null || column.IsEnum || column.IsUnique)
                            return false;
                        if (store.KeyIndex is { Columns: var keyColumns }
                            && keyColumns.Any(key => ReferenceEquals(key, column)
                                || ReferenceEquals(key.Source, property)
                                || string.Equals(key.Name, property.Name, StringComparison.OrdinalIgnoreCase)))
                            return false;
                        if (store.StagePropertyName is { } stageProperty
                            && string.Equals(stageProperty, property.Name, StringComparison.OrdinalIgnoreCase))
                            return false;
                        Node? valueNode;
                        var peerField = SubscriptionPeerFieldName(entry, assign.Value);
                        if (peerField is not null) {
                            var fieldIndex = -1;
                            for (var i = 0; i < fields.Count; i++) {
                                if (string.Equals(fields[i].Name, peerField, StringComparison.Ordinal)) {
                                    fieldIndex = i;
                                    break;
                                }
                            }
                            if (fieldIndex < 0)
                                return false;
                            var field = fields[fieldIndex];
                            if (!string.Equals(StorageTypeName(field.TypeName), column.ClrTypeName, StringComparison.Ordinal))
                                return false;
                            if (!property.Constraints.OfType<OptionalConstraint>().Any())
                                return false;
                            valueNode = new Variable(SubscriptionHookFacts.CarriedParameterName(fieldIndex));
                            if (DateTimeShapeWalker.IsDateTimeType(field.TypeName))
                                valueNode = DateTimeShapeWalker.ToUtc(valueNode);
                        }
                        else if (BulkAssignedValueNode(column, assign.Value) is { } literal) {
                            valueNode = literal;
                        }
                        else {
                            return false;
                        }
                        collected.Add(new BulkAssignment(DomainTypeMapping.ToPascalCase(property.Name), valueNode, column));
                        break;
                    default:
                        return false;
                }
            }
            return true;
        }
    }

    private bool TryBuildSubscriptionSetBasedUpdate(
        Entity entity,
        SubscriptionPlanEntry entry,
        StorageEntity store,
        IReadOnlyList<SubscriptionCarriedField> fields,
        Node aggregateId,
        out Node? executeUpdateStatement) {
        executeUpdateStatement = null;
        if (entry.ConsumerStageName is not null)
            return false;
        // Any stage requirement/policy (an entity stage invariant) needs the lowered Apply body's
        // post-state check, so a bulk ExecuteUpdate must fall back to the row-wise path.
        if (entity.Policies.Count != 0 || entity.Stages.Any(stage => stage.Policies.Count != 0))
            return false;
        if (!TryCollectSubscriptionBulkAssignments(entity, store, entry, fields, out var assignments) || assignments.Count == 0)
            return false;
        var row = new Variable("x");
        var predicate = SubscriptionReceiverPredicate(entity, entry, row, aggregateId);
        if (predicate is null)
            return false;
        Node? changed = null;
        foreach (var assignment in assignments) {
            if (BulkPropertyDiffers(assignment) is not { } differs)
                return false;
            changed = changed is null ? differs : new SN.Or(changed, differs);
        }
        var condition = changed is null ? predicate : new SN.And(predicate, changed);
        Node query = DbMember(Pluralizer.Pluralize(entity.Name));
        query = new Invoke(new Member(query, "Where"), new Lambda([new Parameter("x")], condition));
        var setCalls = new Parameter("s");
        Node chain = new Variable("s");
        foreach (var assignment in assignments) {
            Node property = new Member(new Variable("x"), assignment.PropertyName);
            chain = new Invoke(new Member(chain, "SetProperty"),
                new Lambda([new Parameter("x")], property),
                assignment.ValueNode);
        }
        var versionExpression = new Invoke(
            new Member(new NamedTypeReference("Microsoft.EntityFrameworkCore.EF"), "Property"),
            new Variable("x"),
            new Constant(VersionPropertyNameForHandlers())) {
            TypeArguments = [TypeReference.To(typeof(long))],
        };
        chain = new Invoke(new Member(chain, "SetProperty"),
            new Lambda([new Parameter("x")], versionExpression),
            new Lambda([new Parameter("x")],
                new SN.Add(versionExpression, new Constant(1L))));
        executeUpdateStatement = ConfiguredAwait(new Invoke(
            new Member(query, "ExecuteUpdateAsync"),
            new Lambda([setCalls], chain),
            new Variable("ct")));
        return true;
    }

    private Node SubscriptionReceiverKey(Entity entity, StorageEntity store, Node row) {
        var routeKey = RouteKeyFor(store);
        Node keyExpr;
        if (routeKey.Property is { } keyProperty) {
            keyExpr = PropertyValueRead(keyProperty, row);
        }
        else {
            var entryCall = new Invoke(new Member(Db, "Entry"), row);
            keyExpr = new Member(
                new Invoke(
                    new Member(entryCall, "Property"),
                    new Constant(DbContextGenerator.PrimaryKeyPropertyName(entity, store))) {
                    TypeArguments = [ClrTypeNode(routeKey.ClrType)],
                },
                "CurrentValue");
        }
        var optional = routeKey.Property?.Constraints.OfType<OptionalConstraint>().Any() == true;
        if (string.Equals(routeKey.ClrType, "string", StringComparison.Ordinal))
            return optional ? new SN.Coalesce(keyExpr, new Constant("")) : keyExpr;
        var text = new Invoke(
            new Member(new TypeReference("System.Convert"), "ToString"),
            keyExpr,
            InvariantCulture());
        return new SN.Coalesce(text, new Constant(""));
    }

    private static List<Node> SubscriptionRowGuardNodes(
        Entity entity,
        SubscriptionPlanEntry entry,
        Node row,
        Node aggregateId,
        Node version,
        Node group,
        Node domainResultType,
        Node receiverKey,
        Node delivered,
        Node cycleFailure,
        Node receiverKeyExpression) => [
        new Assignment(receiverKey, receiverKeyExpression),
        new Assignment(
            delivered,
            new Invoke(
                new Member(group, "TryRecordDelivery"),
                new Constant(entry.SubscriptionId),
                aggregateId,
                version,
                receiverKey)),
        new IfStatement(
            new SN.Not(delivered),
            new Block([new ContinueStatement()])),
        new Assignment(
            cycleFailure,
            new Invoke(
                new Member(group, "TryEnter"),
                new Constant(entry.SubscriptionId),
                receiverKey,
                new Constant(1000),
                new Constant($"{entity.Name}.{entry.RelationshipName}"))),
        new IfStatement(
            new NotEqual(cycleFailure, new Constant(null!)),
            new Block([new Return(new Invoke(
                new Member(domainResultType, "Failure"),
                cycleFailure))])),
    ];

    private IReadOnlyList<MethodDefinitionNode>? BuildSubscriptionHandlerMethod(
        Entity entity,
        SubscriptionPlanEntry entry,
        IReadOnlyDictionary<string, ContractDependency> dependencies) {
        var store = GetStorageEntity(entity);
        var fields = SubscriptionCarriedFields(entry);
        var applyMethodName = ApplyMethodName(entity, entry);
        // The apply body reads the actor (#1504 slice 7): the producer's principal comes in with the
        // delivery, and each stored actor row is resolved once before the receiver rows load.
        var principalVar = new Variable("principal");
        var seamArguments = new Dictionary<string, Node>(StringComparer.Ordinal);
        var actorVariables = new Dictionary<string, Variable>(StringComparer.Ordinal);
        var needsPrincipal = false;
        foreach (var parameter in ModuleMethod(entity, applyMethodName)?.Parameters ?? []) {
            if (IsPrincipalSeam(parameter)) {
                needsPrincipal = true;
                seamArguments[parameter.Name] = principalVar;
            }
            else if (TryActorSeam(parameter, out var actorSeam)) {
                needsPrincipal = true;
                var actorVariable = new Variable("__actor_" + actorSeam + "Row") {
                    DeclaredType = new OptionalTypeReference(new NamedTypeReference(actorSeam)),
                };
                actorVariables[actorSeam] = actorVariable;
                seamArguments[parameter.Name] = actorVariable;
            }
        }
        var applyArgs = SubscriptionApplyArguments(entity, applyMethodName, fields, dependencies, seamArguments);
        if (Refusal is not null)
            return null;
        var capturedCreatedTargets = CapturedCreatedTargets(entity, entry.Effects);

        var domainResultType = new NamedTypeReference("DomainResult", "Poly.Runtime");
        var taskType = new NamedTypeReference(TaskTypeName, TypeArguments: [domainResultType]);
        var aggregateId = new Variable("aggregateId");
        var parameters = new List<Parameter> {
            new("aggregateId", ClrTypeNode("string")),
            new("version", ClrTypeNode("long")),
        };
        for (var index = 0; index < fields.Count; index++)
            parameters.Add(new Parameter(SubscriptionHookFacts.CarriedParameterName(index), fields[index].TypeNode));
        parameters.Add(CancellationTokenParameter());
        // Direct callers and reused contexts must flush already-tracked rows through the change tracker;
        // a host adapter with a fresh context has no tracked rows and passes false to skip that scan.
        parameters.Add(new Parameter("checkTracked", TypeReference.To(typeof(bool)), new Constant(true)));
        if (needsPrincipal)
            parameters.Add(new Parameter(principalVar.Name,
                new OptionalTypeReference(new NamedTypeReference("Principal", "Poly.Runtime")),
                new Constant(null!)));

        var nodes = new List<Node>();
        var locals = new List<Node>();
        if (actorVariables.Count > 0) {
            var actorNames = actorVariables.Keys.ToList();
            var upserts = actorNames.Where(name => StoresActor(entity, applyMethodName, name)).ToList();
            var resolutionNodes = new List<Node>();
            foreach (var actorName in actorNames) {
                locals.Add(actorVariables[actorName]);
                AddActorResolutionStatements(resolutionNodes, actorName, actorVariables[actorName], principalVar,
                    upsert: upserts.Contains(actorName, StringComparer.Ordinal));
            }
            if (upserts.Count > 0) {
                var takenNames = new HashSet<string>(StringComparer.Ordinal) {
                    "aggregateId", "version", "ct", "checkTracked", "principal", "entities", "entity",
                };
                AddActorUpsertPersistenceStatements(
                    nodes, locals, takenNames, resolutionNodes, actorNames,
                    upserts.Select(name => actorVariables[name]).ToList(), principalVar, new Variable("ct"));
            }
            else {
                nodes.AddRange(resolutionNodes);
            }
        }
        var groupVar = new Variable("__subscriptionGroup");
        var versionNode = new Variable("version");
        var checkTrackedVar = new Variable("checkTracked");

        var navigation = entry.ReceiverKeyPropertyName is null
            ? entity.Navigations.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, entry.RelationshipName, StringComparison.Ordinal))
            : null;
        var isLocalCollection = navigation is not null
            && navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;

        Node? executeUpdate = null;
        if (!isLocalCollection && !needsPrincipal)
            TryBuildSubscriptionSetBasedUpdate(entity, entry, store, fields, aggregateId, out executeUpdate);
        if (executeUpdate is not null) {
            var trackedChangedVar = new Variable("trackedChanged");
            var trackedFailureVar = new Variable("failure") {
                DeclaredType = new OptionalTypeReference(new NamedTypeReference("DomainFailure", "Poly.Runtime")),
            };
            var trackedEntriesVar = new Variable("trackedEntries");
            _handlersNeedLinq = true;
            var trackedEntryVar = new Variable("trackedEntry");
            var trackedEntityVar = new Variable("entity");
            var trackedResultVar = new Variable("result");
            var trackedBody = new List<Node> {
                new Assignment(trackedEntityVar, new Member(trackedEntryVar, "Entity")),
            };
            if (navigation is not null && !isLocalCollection) {
                var navigationName = DomainTypeMapping.ToPascalCase(navigation.Name);
                var navigationMember = new Member(trackedEntityVar, navigationName);
                var entryCall = new Invoke(new Member(Db, "Entry"), trackedEntityVar);
                var reference = new Invoke(
                    new Member(entryCall, "Reference"),
                    new Lambda([new Parameter("e")], new Member(new Variable("e"), navigationName)));
                var load = ConfiguredAwait(new Invoke(new Member(reference, "LoadAsync"), new Variable("ct")));
                trackedBody.Add(new IfStatement(
                    new Equal(navigationMember, new Constant(null!)),
                    new Block([load])));
            }
            var trackedPredicate = SubscriptionReceiverPredicate(entity, entry, trackedEntityVar, aggregateId)!;
            var trackedKeyVar = new Variable("trackedReceiverKey");
            var trackedDeliveredVar = new Variable("trackedDelivered");
            var trackedCycleFailureVar = new Variable("trackedCycleFailure");
            trackedBody.Add(new IfStatement(
                new SN.Not(trackedPredicate),
                new Block([new ContinueStatement()])));
            trackedBody.AddRange(SubscriptionRowGuardNodes(
                entity, entry, trackedEntityVar, aggregateId, versionNode, groupVar, domainResultType,
                trackedKeyVar, trackedDeliveredVar, trackedCycleFailureVar,
                SubscriptionReceiverKey(entity, store, trackedEntityVar)));
            trackedBody.Add(new Assignment(trackedChangedVar, new Constant(true)));
            trackedBody.Add(new Assignment(
                trackedResultVar,
                AwaitIfAsync(entity.Name, applyMethodName,
                    new Invoke(new Member(trackedEntityVar, applyMethodName), [.. applyArgs]))));
            Variable? trackedCreatedItems = null;
            if (capturedCreatedTargets.Count > 0) {
                trackedCreatedItems = new Variable("__createdItems");
                trackedBody.Add(new Assignment(trackedCreatedItems,
                    new Invoke(new Member(trackedEntityVar, "__TakeCreated"))));
            }
            trackedBody.Add(new IfStatement(
                new SN.Not(new Member(trackedResultVar, "IsSuccess")),
                new Block([new Return(trackedResultVar)])));
            if (trackedCreatedItems is not null)
                trackedBody.AddRange(AttachCapturedCreated(trackedCreatedItems, capturedCreatedTargets));
            var trackedLoopLocals = new List<Node> {
                trackedEntityVar, trackedResultVar, trackedKeyVar, trackedDeliveredVar, trackedCycleFailureVar,
            };
            if (trackedCreatedItems is not null)
                trackedLoopLocals.Add(trackedCreatedItems);
            var trackedLoop = new ForEachLoop(
                trackedEntryVar,
                trackedEntriesVar,
                new Block(trackedBody, trackedLoopLocals));
            var trackedFlush = new Block(
                [
                    new Assignment(trackedChangedVar, new Constant(false)),
                    new Assignment(
                        trackedEntriesVar,
                        new Invoke(
                            new Member(
                                new Invoke(new Member(new Member(Db, "ChangeTracker"), "Entries")) {
                                    TypeArguments = [new TypeReference(VisibleType(entity.Name))],
                                },
                                "ToList"))),
                    trackedLoop,
                    new IfStatement(
                        new SN.And(
                            trackedChangedVar,
                            new Invoke(new Member(new Member(Db, "ChangeTracker"), "HasChanges"))),
                        new Block([
                            new Assignment(trackedFailureVar, SharedSaveCall(entity, new Constant(null!), new Variable("ct"))),
                            new IfStatement(
                                new NotEqual(trackedFailureVar, new Constant(null!)),
                                new Block([new Return(new Invoke(new Member(domainResultType, "Failure"), trackedFailureVar))])),
                        ])),
                ],
                [trackedChangedVar, trackedEntriesVar, trackedFailureVar]);
            var relationalBody = new List<Node> {
                new IfStatement(checkTrackedVar, trackedFlush),
                executeUpdate!,
                new Return(SuccessExpression(domainResultType, true)),
            };
            nodes.Add(new IfStatement(
                new Invoke(new Member(new Member(Db, "Database"), "IsRelational")),
                new Block(relationalBody)));
        }

        // Row-wise path (also the non-relational fallback).
        var predicate = SubscriptionReceiverPredicate(entity, entry, new Variable("x"), aggregateId);
        if (predicate is null)
            throw new InvalidOperationException(
                $"Subscription '{entry.SubscriptionId}' on entity '{entity.Name}' cannot resolve its receiver relationship '{entry.RelationshipName}'.");
        Node query = new Invoke(
            new Member(DbMember(Pluralizer.Pluralize(entity.Name)), "Where"),
            new Lambda([new Parameter("x")], predicate));
        var loadPlan = QueryLoadPlans.FindSubscriptionEntryPlan(entry)
            ?? throw new InvalidOperationException(
                $"QueryLoadPlanMetadata has no subscription entry plan for '{entry.SubscriptionId}'.");
        var rootPlan = loadPlan.RootPlans.FirstOrDefault(root => string.Equals(root.Name, "this", StringComparison.Ordinal))
            ?? new QueryLoadRootPlan("this", entity.Name, [], loadPlan.Estimates, QueryLoadShape.Single,
                QueryLoadSplitReason.None, null, false);
        query = BuildLoadedQuery(query, rootPlan, noTracking: false);
        _handlersNeedLinq = true;
        var entitiesVar = new Variable("entities");
        locals.Add(entitiesVar);
        nodes.Add(new Assignment(
            entitiesVar,
            ConfiguredAwait(new Invoke(new Member(query, "ToListAsync"), new Variable("ct")))));
        nodes.Add(new IfStatement(
            new Equal(new Member(entitiesVar, "Count"), new Constant(0)),
            new Block([new Return(SuccessExpression(domainResultType, true))])));

        var routeKey = RouteKeyFor(store);
        Node ReceiverKeyOf(Node row) {
            if (routeKey.Property is { } keyProperty)
                return PropertyValueRead(keyProperty, row);
            var entryCall = new Invoke(new Member(Db, "Entry"), row);
            return new Member(
                new Invoke(
                    new Member(entryCall, "Property"),
                    new Constant(DbContextGenerator.PrimaryKeyPropertyName(entity, store))) {
                    TypeArguments = [ClrTypeNode(routeKey.ClrType)],
                },
                "CurrentValue");
        }
        var first = new Variable("a");
        var second = new Variable("b");
        Node compare;
        if (string.Equals(routeKey.ClrType, "string", StringComparison.Ordinal)) {
            compare = new Invoke(
                new Member(new Member(new NamedTypeReference("System.StringComparer"), "Ordinal"), "Compare"),
                ReceiverKeyOf(first),
                ReceiverKeyOf(second));
        }
        else {
            compare = new Invoke(
                new Member(
                    new Member(
                        new NamedTypeReference("System.Collections.Generic.Comparer", TypeArguments: [ClrTypeNode(routeKey.ClrType)]),
                        "Default"),
                    "Compare"),
                ReceiverKeyOf(first),
                ReceiverKeyOf(second));
        }
        nodes.Add(new Invoke(
            new Member(entitiesVar, "Sort"),
            new Lambda([new Parameter("a"), new Parameter("b")], compare)
        ));

        var loopEntityVar = new Variable("entity");
        var loopResultVar = new Variable("rowResult");
        var loopReceiverKeyVar = new Variable("rowReceiverKey");
        var loopDeliveredVar = new Variable("rowDelivered");
        var loopCycleFailureVar = new Variable("rowCycleFailure");
        var loopBody = new List<Node>();
        loopBody.AddRange(SubscriptionRowGuardNodes(
            entity, entry, loopEntityVar, aggregateId, versionNode, groupVar, domainResultType,
            loopReceiverKeyVar, loopDeliveredVar, loopCycleFailureVar,
            SubscriptionReceiverKey(entity, store, loopEntityVar)));
        loopBody.Add(new Assignment(
            loopResultVar,
            AwaitIfAsync(entity.Name, applyMethodName,
                new Invoke(new Member(loopEntityVar, applyMethodName), [.. applyArgs]))));
        Variable? loopCreatedItems = null;
        if (capturedCreatedTargets.Count > 0) {
            loopCreatedItems = new Variable("__createdItems");
            loopBody.Add(new Assignment(loopCreatedItems,
                new Invoke(new Member(loopEntityVar, "__TakeCreated"))));
        }
        loopBody.Add(new IfStatement(
            new SN.Not(new Member(loopResultVar, "IsSuccess")),
            new Block([new Return(loopResultVar)])));
        if (loopCreatedItems is not null)
            loopBody.AddRange(AttachCapturedCreated(loopCreatedItems, capturedCreatedTargets));
        var loopLocals = new List<Node> {
            loopResultVar, loopReceiverKeyVar, loopDeliveredVar, loopCycleFailureVar,
        };
        if (loopCreatedItems is not null)
            loopLocals.Add(loopCreatedItems);
        nodes.Add(new ForEachLoop(loopEntityVar, entitiesVar, new Block(loopBody, loopLocals)));

        if (!EffectsAreReadOnly(entry.Effects)) {
            var rowFailureVar = new Variable("rowFailure") {
                DeclaredType = new OptionalTypeReference(new NamedTypeReference("DomainFailure", "Poly.Runtime")),
            };
            locals.Add(rowFailureVar);
            nodes.Add(new Assignment(rowFailureVar, SharedSaveCall(entity, new Constant(null!), new Variable("ct"))));
            nodes.Add(new IfStatement(
                new NotEqual(rowFailureVar, new Constant(null!)),
                new Block([new Return(new Invoke(new Member(domainResultType, "Failure"), rowFailureVar))])));
        }
        nodes.Add(new Return(SuccessExpression(domainResultType, true)));

        var method = new MethodDefinitionNode(
            ConsumerActionMethodName(entity, entry),
            taskType,
            parameters,
            new UsingStatement(
                new Assignment(groupVar, new Invoke(
                    new Member(new NamedTypeReference("WorkspaceSubscriptionGroup", "Poly.Runtime"), "Enter"))),
                new Block(nodes, locals)),
            IsAsync: true);
        if (executeUpdate is null) {
            method = method with {
                Attributes = [
                    new AttributeNode(
                        "System.Diagnostics.CodeAnalysis.SuppressMessage(\"Style\", \"IDE0060:Remove unused parameter\", Justification = \"Generated subscription handler takes checkTracked for host adapter parity; the row-wise path always loads tracked rows.\")",
                        [])
                ],
            };
        }
        return WithTracing(
            method,
            "TraceSubscriptionAsync", _domain.Name, entity.Name, entry.SubscriptionId);
    }
}