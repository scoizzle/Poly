using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;

using ModelContextProtocol.Server;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Runtime;
using Poly.Interpretation.Vm;
using Poly.Mcp.Sessions;
using Poly.Interpretation;

namespace Poly.Mcp.Tools;

/// <summary>
/// Runtime MCP tools: instance creation, inspection, and action execution.
/// They run the lowered operation module through the session's
/// <see cref="ModuleInstanceExecutor"/> — not new domain IR. An instance is the
/// module's dictionary, tracked by executor id; the tool layer only converts JSON
/// and renders snapshots.
/// </summary>
internal sealed class RuntimeTool(ISessionStore store, ILogger<RuntimeTool> logger) {
    // ── Shared helpers ──────────────────────────────────────────

    /// <summary>Rendered stage for an entity that defines none.</summary>
    private const string NoStage = "(none)";

    /// <summary>Rendered value for a collection nav (and for an unreachable peer).</summary>
    private const string LinkedMarker = "#linked";

    private static string RenderStage(string? stage) => stage ?? NoStage;

    private static DomainToolResponse Failure_NotFound(string sessionId) =>
        new(Success: false,
            Message: $"Session '{sessionId}' not found.",
            Affordances: ["create_domain_session", "list_sessions"]);

    private union JsonElementConversion(ConvertedJsonValue, UnrepresentableJsonNumber);

    private sealed record ConvertedJsonValue(object? Value);

    private sealed record UnrepresentableJsonNumber(string Message);

    /// <summary>
    /// A JSON value as the CLR value a property takes. A number outside both ranges is a failed conversion
    /// the caller reports, not an exception to unwind.
    /// </summary>
    private static JsonElementConversion TryJsonElementToValue(JsonElement je) {
        switch (je.ValueKind) {
            case JsonValueKind.Number:
                // A JSON number stays a `long` when it is integral, including `1.0`.
                // A fraction stays a `decimal` so the property type can accept or reject it.
                if (je.TryGetInt64(out var integral))
                    return new ConvertedJsonValue(integral);
                if (je.TryGetDecimal(out var dec))
                    return new ConvertedJsonValue(dec);
                return new UnrepresentableJsonNumber(
                    $"Number is integral; '{je.GetRawText()}' is not a valid Number. Use Decimal.");
            case JsonValueKind.True:
                return new ConvertedJsonValue(true);
            case JsonValueKind.False:
                return new ConvertedJsonValue(false);
            case JsonValueKind.String:
                return new ConvertedJsonValue(je.GetString());
            case JsonValueKind.Null:
                return new ConvertedJsonValue(null);
            default:
                return new ConvertedJsonValue(je.GetRawText());
        }
    }

    /// <summary>
    /// One property value for an MCP snapshot. Scalars render as their string form.
    /// A navigation renders as <c>#instanceId</c> — the handle the instance tools
    /// take — or <c>#linked</c> when the peer is not reachable by id in this session;
    /// a collection nav is <c>#linked</c> (its ids stay in navigationLinks). No
    /// runtime type ever reaches the answer.
    /// </summary>
    /// <remarks>
    /// A temporal value renders as culture-invariant ISO 8601 with the stored precision
    /// (#656): the host's short format is ambiguous across locales, drops the fraction and
    /// the zone, and cannot be fed back into <c>create</c>.
    /// </remarks>
    private static string RenderPropertyValue(object? value, ModuleInstanceExecutor executor) =>
        value switch {
            IDictionary<string, object?> navigation =>
                executor.TryFind(navigation, out var peer) && peer is not null ? $"#{peer.Id}" : LinkedMarker,
            string text => text,
            DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTime dateTime => dateTime.ToString("O", CultureInfo.InvariantCulture),
            TimeOnly time => time.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            System.Collections.IEnumerable => LinkedMarker,
            _ => value?.ToString() ?? "(null)"
        };

    private const string CurrentStageKey = "CurrentStage";

    /// <summary>
    /// The stage the instance is in. The module leaves the key unset until the first
    /// transition, so an unset key on a staged entity is its first stage. That reading holds
    /// only while <c>Create</c> always writes <c>CurrentStage</c>; see L-04 before changing it.
    /// </summary>
    private static string? StageOf(McpSessionState state, ModuleInstance instance) =>
        instance.Bag.TryGetValue(CurrentStageKey, out var stage) && stage is not null
            ? Convert.ToString(stage, CultureInfo.InvariantCulture)
            : EntityOf(state, instance)?.InitialStage?.Name;

    private static Entity? EntityOf(McpSessionState state, ModuleInstance instance) =>
        state.Domain.Types.OfType<Entity>()
            .FirstOrDefault(e => string.Equals(e.Name, instance.EntityName, StringComparison.Ordinal));

    /// <summary>
    /// The properties an MCP snapshot reports: the entity's declared properties, then
    /// each to-one navigation the bag holds. The stage key, collection fields and the
    /// subscriber registry stay in the bag for the module and are not properties.
    /// </summary>
    private static List<KeyValuePair<string, object?>> SnapshotEntries(
        McpSessionState state, ModuleInstance instance, ModuleInstanceExecutor? executor = null) {
        var entries = new List<KeyValuePair<string, object?>>();
        var declared = new HashSet<string>(StringComparer.Ordinal);
        if (EntityOf(state, instance) is { } entity) {
            foreach (var property in entity.Properties) {
                declared.Add(property.Name);
                if (instance.Bag.TryGetValue(property.Name, out var value))
                    entries.Add(new(property.Name, value));
            }
        }
        foreach (var (key, value) in instance.Bag) {
            if (!declared.Contains(key) && value is IDictionary<string, object?>)
                entries.Add(new(key, value));
        }
        if (executor is not null && EntityOf(state, instance) is { } navEntity) {
            foreach (var navigation in navEntity.Navigations) {
                if (navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany)
                    continue;
                var key = DomainTypeMapping.ToPascalCase(navigation.Name);
                if (entries.Any(entry => string.Equals(entry.Key, key, StringComparison.Ordinal)))
                    continue;
                if (executor.LinkedTargets(navigation.Name, instance) is [var target, ..])
                    entries.Add(new(key, target.Bag));
            }
        }
        return entries;
    }

    private static InstanceSnapshotData BuildSnapshot(
        McpSessionState state, ModuleInstance instance, int createdChildCount = 0) {
        var executor = state.Executor;
        var props = new List<PropertyValueData>();
        foreach (var (key, value) in SnapshotEntries(state, instance, executor))
            props.Add(new PropertyValueData(key, RenderPropertyValue(value, executor)));
        return new InstanceSnapshotData(
            InstanceId: instance.Id,
            EntityName: instance.EntityName,
            CurrentStage: RenderStage(StageOf(state, instance)),
            Properties: props,
            CreatedChildCount: createdChildCount,
            NavigationLinks: []
        );
    }

    // ── DTOs ────────────────────────────────────────────────────

    internal sealed record PropertyValueData(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("value")] string Value
    );

    internal sealed record InstanceSnapshotData(
        [property: JsonPropertyName("instanceId")] string InstanceId,
        [property: JsonPropertyName("entityName")] string EntityName,
        [property: JsonPropertyName("currentStage")] string CurrentStage,
        [property: JsonPropertyName("properties")] IReadOnlyList<PropertyValueData> Properties,
        [property: JsonPropertyName("createdChildCount")] int CreatedChildCount,
        [property: JsonPropertyName("navigationLinks")] IReadOnlyList<NavigationLinkData> NavigationLinks
    );

    internal sealed record NavigationLinkData(
        [property: JsonPropertyName("relationshipName")] string RelationshipName,
        [property: JsonPropertyName("direction")] string Direction,
        [property: JsonPropertyName("linkedInstanceIds")] IReadOnlyList<string> LinkedInstanceIds
    );

    internal sealed record InstanceSummaryData(
        [property: JsonPropertyName("instanceId")] string InstanceId,
        [property: JsonPropertyName("entityName")] string EntityName,
        [property: JsonPropertyName("currentStage")] string CurrentStage,
        [property: JsonPropertyName("propertyCount")] int PropertyCount
    );

    /// <summary>The one typed failure projection MCP runtime tools expose: kind, element path,
    /// guard and message from the module outcome or a host-input refusal, plus the authored
    /// message's catalog key and default template (#1982) when the failure has one.</summary>
    internal sealed record FailureData(
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("elementPath")] string? ElementPath,
        [property: JsonPropertyName("guard")] string? Guard,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("code")] string Code = "",
        [property: JsonPropertyName("messageKey")] string? MessageKey = null,
        [property: JsonPropertyName("messageTemplate")] string? MessageTemplate = null
    ) {
        public static FailureData From(ModuleFailure failure) =>
            new(failure.Kind.ToString(), failure.ElementPath, failure.Guard, failure.Message, failure.Code, failure.MessageKey, failure.MessageTemplate);

        public static FailureData Argument(string? elementPath, string message) =>
            new(nameof(FailureKind.Argument), elementPath, null, message, nameof(FailureKind.Argument));
    }

    internal sealed record InvokeActionResultData(
        [property: JsonPropertyName("actionName")] string ActionName,
        [property: JsonPropertyName("succeeded")] bool Succeeded,
        [property: JsonPropertyName("newStage")] string? NewStage,
        [property: JsonPropertyName("failedGuards")] IReadOnlyList<string>? FailedGuards,
        [property: JsonPropertyName("errorMessage")] string? ErrorMessage,
        [property: JsonPropertyName("returnTypeName")] string? ReturnTypeName = null,
        [property: JsonPropertyName("returnInstanceId")] string? ReturnInstanceId = null,
        [property: JsonPropertyName("failure")] FailureData? Failure = null
    );

    // ── RT.1: create_instance ──────────────────────────────────

    /// <summary>
    /// Creates a runtime instance of a domain entity. The instance is registered
    /// in the session's instance store, enabling lifecycle operations, action
    /// execution, and stage subscription fan-out. Returns the instance ID and
    /// a snapshot of initial stage and property values.
    /// </summary>
    public DomainToolResponse CreateInstance(
        [Description("Session ID")] string sessionId,
        [Description("Name of the entity to instantiate")] string entityName,
        [Description("Optional JSON object of initial property values, " +
            "e.g. {\"Name\":\"Alice\",\"Age\":30,\"Status\":\"Active\"}. Values are coerced to the " +
            "declared property types: Date/DateTime/Time/Duration properties accept ISO strings " +
            "(\"2026-01-01\", \"2026-01-01T00:00:00Z\", \"09:00:00\", \"00:30:00\"), Guid accepts " +
            "guid strings, and wrong-typed values fail the call. A singular navigation takes the id of an " +
            "existing instance of its target, e.g. {\"Name\":\"Grace\",\"account\":\"<account id>\"}: a " +
            "required one must be given here, an optional one may be.")]
        string? propertiesJson = null,
        [Description("Optional host-supplied principal for this operation.")] Principal? principal = null) =>
        CreateInstance(sessionId, entityName, propertiesJson, aliases: null, principal);

    /// <summary>
    /// <see cref="CreateInstance(string, string, string?)"/>, with a scenario's step aliases: a navigation
    /// value that names an alias is the instance that alias was given to.
    /// </summary>
    internal DomainToolResponse CreateInstance(
        string sessionId, string entityName, string? propertiesJson, IReadOnlyDictionary<string, string>? aliases,
        Principal? principal = null) {
        if (!store.TryGet(sessionId, out var state))
            return Failure_NotFound(sessionId);
        logger.LogDebug("create_instance {SessionId} {Entity}", sessionId, entityName);

        // Resolve entity
        var entity = state.Domain.Types.OfType<Entity>()
            .FirstOrDefault(e => string.Equals(e.Name, entityName, StringComparison.Ordinal));
        if (entity is null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Entity '{entityName}' not found in domain '{state.Domain.Name}'. " +
                    $"Available: {string.Join(", ", state.Domain.Types.OfType<Entity>().Select(e => e.Name))}.",
                SessionId: sessionId,
                Affordances: ["get_domain_overview", "add"]);

        // Parse property values
        Dictionary<string, object?>? propertyValues = null;
        Dictionary<string, JsonElement>? parsed = null;
        if (!string.IsNullOrWhiteSpace(propertiesJson)) {
            try {
                parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(propertiesJson);
                if (parsed is not null) {
                    propertyValues = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (key, je) in parsed) {
                        switch (TryJsonElementToValue(je)) {
                            case ConvertedJsonValue converted:
                                propertyValues[key] = converted.Value;
                                break;
                            case UnrepresentableJsonNumber invalid:
                                return new DomainToolResponse(
                                    Success: false,
                                    Message: $"Invalid properties JSON: {invalid.Message}",
                                    SessionId: sessionId,
                                    Affordances: ["get_entity_detail"]);
                        }
                    }
                }
            }
            catch (Exception ex) {
                return new DomainToolResponse(
                    Success: false,
                    Message: $"Invalid properties JSON: {ex.Message}",
                    SessionId: sessionId,
                    Affordances: ["get_entity_detail"]);
            }
        }

        var unknown = propertyValues?.Keys.FirstOrDefault(key =>
            !entity.Properties.Any(p => string.Equals(p.Name, key, StringComparison.Ordinal))
            && !entity.Navigations.Any(n => string.Equals(n.Name, key, StringComparison.Ordinal)));
        if (unknown is not null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Failed to create instance: Property '{unknown}' does not exist on entity '{entity.Name}'. " +
                    $"Available: {string.Join(", ", entity.Properties.Select(p => p.Name).Concat(entity.Navigations.Where(IsCreateLink).Select(n => n.Name)))}.",
                SessionId: sessionId,
                Affordances: ["get_entity_detail"]);

        // A singular navigation's value is the id of an existing instance of its target (L-15a, owner ruling
        // 2026-11-14), resolved the way invoke_action resolves an entity-typed argument. A bad value fails on
        // the navigation with the kind a bad action argument gets.
        foreach (var navigation in entity.Navigations) {
            if (propertyValues is null || !propertyValues.ContainsKey(navigation.Name))
                continue;
            // Null is the absence of a value (owner ruling 2026-11-13): the link is omitted, so the module answers.
            if (parsed![navigation.Name].ValueKind == JsonValueKind.Null) {
                propertyValues.Remove(navigation.Name);
                continue;
            }
            var path = $"{entity.Name}.{navigation.Name}";
            var targetName = navigation.Target.TypeName;
            if (!IsCreateLink(navigation))
                return LinkFailure(sessionId, path, navigation.SourceOwnsTarget
                    ? $"Navigation '{navigation.Name}' is an owned part: its owner's `create in` creates it."
                    : $"Navigation '{navigation.Name}' is a collection: create takes a singular navigation's instance id; link each item after create with link.");
            if (parsed![navigation.Name] is not { ValueKind: JsonValueKind.String } idElement)
                return LinkFailure(sessionId, path,
                    $"Navigation '{navigation.Name}' takes the id of an existing '{targetName}' instance; got {parsed[navigation.Name].GetRawText()}.");
            var id = idElement.GetString()!;
            if (aliases is not null && aliases.TryGetValue(id, out var aliased))
                id = aliased;
            if (!state.Executor.TryGet(id, out var linked) || linked is null)
                return LinkFailure(sessionId, path, $"Navigation '{navigation.Name}': instance '{id}' of '{targetName}' not found.");
            if (!string.Equals(linked.EntityName, targetName, StringComparison.Ordinal))
                return LinkFailure(sessionId, path,
                    $"Navigation '{navigation.Name}': instance '{linked.Id}' is a '{linked.EntityName}', expected '{targetName}'.");
            propertyValues[navigation.Name] = linked.Id;
        }

        // The executor runs the cached static Create on a dictionary, coerces the
        // JSON-ish values to the declared types, and registers the instance by id.
        // A caller-input refusal (unknown property, wrong type, missing value) is the outcome's
        // failure; this catch is the BOUNDARY where the module's own body throws its refusal.
        ModuleOutcome outcome;
        try {
            outcome = state.Executor.Create(
                entityName, propertyValues ?? new Dictionary<string, object?>(StringComparer.Ordinal), principal);
        }
        catch (Exception ex) when (ex is ConstraintFailureException or VmStackOverflowException) {
            return new DomainToolResponse(
                Success: false,
                Message: $"Failed to create instance: {ex.Message}",
                SessionId: sessionId,
                Affordances: ["get_entity_detail"]);
        }
        if (!outcome.Succeeded || outcome.Instance is not { } instance)
            return new DomainToolResponse(
                Success: false,
                Message: $"Failed to create instance: {outcome.Error}",
                SessionId: sessionId,
                Data: outcome.Failure is { } failure
                    ? new { failure = FailureData.From(failure) }
                    : null,
                Affordances: ["get_entity_detail"]);

        var snapshot = BuildSnapshot(state, instance, outcome.CreatedChildren.Count);
        return new DomainToolResponse(
            Success: true,
            Message: $"Instance '{instance.Id}' of entity '{entityName}' created. Stage: '{RenderStage(StageOf(state, instance))}'.",
            SessionId: sessionId,
            Data: new { instance = snapshot },
            Affordances: ["get_instance", "invoke_action", "evaluate_policy", "link_instances", "list_instances"]);
    }

    /// <summary>A singular navigation that is not an owned part: the links a create may take.</summary>
    private static bool IsCreateLink(Relationship navigation) =>
        navigation.Cardinality is RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne
        && !navigation.SourceOwnsTarget;

    private static DomainToolResponse LinkFailure(string sessionId, string elementPath, string message) =>
        new(
            Success: false,
            Message: $"Failed to create instance: {message}",
            SessionId: sessionId,
            Data: new { failure = FailureData.Argument(elementPath, message) },
            Affordances: ["get_entity_detail", "list_instances"]);

    // ── RT.2: link_instances ───────────────────────────────────

    /// <summary>
    /// Links two runtime instances via a named relationship, creating an edge
    /// in the session's instance store. Enables cross-entity policy evaluation
    /// (e.g. Collection quantifiers like <c>any orders where Total > 100</c>) and
    /// stage-subscription fan-out.
    ///
    /// Both instances must already exist (created via <c>create_instance</c>).
    /// The relationship must be defined in the domain model between the entities.
    /// Calling Link multiple times with the same arguments is idempotent.
    ///
    /// To evaluate a policy that reads linked targets, call
    /// <c>evaluate_policy(instanceId=sourceId)</c> after linking.
    /// </summary>
    public DomainToolResponse LinkInstances(
        [Description("Session ID")] string sessionId,
        [Description("Instance ID of the source (owning) instance")] string sourceInstanceId,
        [Description("Relationship name as defined in the domain (e.g. 'orders', 'loans')")] string relationshipName,
        [Description("Instance ID of the target (owned) instance")] string targetInstanceId) {
        if (!store.TryGet(sessionId, out var state))
            return Failure_NotFound(sessionId);

        if (state.ExecutorIfCreated is not { } executor || !executor.TryGet(sourceInstanceId, out var source) || source is null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Source instance '{sourceInstanceId}' not found.",
                SessionId: sessionId,
                Affordances: ["create_instance", "list_instances"]);

        if (!executor.TryGet(targetInstanceId, out var target) || target is null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Target instance '{targetInstanceId}' not found.",
                SessionId: sessionId,
                Affordances: ["create_instance", "list_instances"]);

        // Validate relationship exists in domain model and entity ends match.
        // Relationship identity is (source entity, name); the instances disambiguate
        // a name declared on multiple source entities.
        var relationship = (state.LatestAnalysis?.GetAllRelationships(state.Domain) ?? [])
            .FirstOrDefault(r => string.Equals(r.Name, relationshipName, StringComparison.Ordinal)
                && (string.Equals(r.Source.TypeName, source.EntityName, StringComparison.Ordinal)
                    || string.Equals(r.Target.TypeName, source.EntityName, StringComparison.Ordinal)));
        if (relationship is null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Relationship '{relationshipName}' not found in domain '{state.Domain.Name}'. " +
                    $"Available: {string.Join(", ", (state.LatestAnalysis?.GetAllRelationships(state.Domain) ?? []).Select(r => r.Name))}.",
                SessionId: sessionId,
                Affordances: ["get_relationships"]);

        var sourceEntityName = source.EntityName;
        var targetEntityName = target.EntityName;
        var sourceMatch = string.Equals(relationship.Source.TypeName, sourceEntityName, StringComparison.Ordinal);
        var targetMatch = string.Equals(relationship.Target.TypeName, targetEntityName, StringComparison.Ordinal);
        if (!sourceMatch || !targetMatch) {
            // Also check reversed (target is source side of relationship)
            var revSourceMatch = string.Equals(relationship.Source.TypeName, targetEntityName, StringComparison.Ordinal);
            var revTargetMatch = string.Equals(relationship.Target.TypeName, sourceEntityName, StringComparison.Ordinal);
            if (revSourceMatch && revTargetMatch)
                return new DomainToolResponse(
                    Success: false,
                    Message: $"Relationship '{relationshipName}' connects '{relationship.Source.TypeName}' → '{relationship.Target.TypeName}', " +
                        $"but the source/target instance IDs are reversed for a directed link. " +
                        $"Pass source instance (entity '{relationship.Source.TypeName}') first, then target (entity '{relationship.Target.TypeName}').",
                    SessionId: sessionId,
                    Affordances: ["get_relationships", "get_entity_detail"]);

            return new DomainToolResponse(
                Success: false,
                Message: $"Relationship '{relationshipName}' connects '{relationship.Source.TypeName}' → '{relationship.Target.TypeName}', " +
                    $"but the provided instances are of types '{sourceEntityName}' and '{targetEntityName}'.",
                SessionId: sessionId,
                Affordances: ["get_relationships", "get_entity_detail"]);
        }

        ModuleOutcome linked = executor.Link(relationshipName, source, target);
        if (!linked.Succeeded)
            return new DomainToolResponse(
                Success: false,
                Message: $"Failed to link instances: {linked.Error}",
                SessionId: sessionId,
                Data: linked.Failure is { } failure ? new { failure = FailureData.From(failure) } : null,
                Affordances: ["get_relationships", "get_entity_detail"]);

        return new DomainToolResponse(
            Success: true,
            Message: $"Linked '{sourceInstanceId}' → '{targetInstanceId}' via '{relationshipName}'.",
            SessionId: sessionId,
            Data: new { sourceInstanceId, relationshipName, targetInstanceId },
            Affordances: ["link_instances", "evaluate_policy", "invoke_action", "list_instances"]);
    }

    // ── RT.2b: unlink_instances ────────────────────────────────

    /// <summary>
    /// Removes a link between two runtime instances for a named relationship.
    /// Both instances must already exist and be linked via <c>link_instances</c>.
    /// Fails if the link does not exist (fail-closed). A required to-one cannot be
    /// unlinked: delete the instance and create a new one to move it.
    /// </summary>
    public DomainToolResponse UnlinkInstances(
        [Description("Session ID")] string sessionId,
        [Description("Instance ID of the source (owning) instance")] string sourceInstanceId,
        [Description("Relationship name as defined in the domain (e.g. 'orders', 'loans')")] string relationshipName,
        [Description("Instance ID of the target (owned) instance")] string targetInstanceId) {
        if (!store.TryGet(sessionId, out var state))
            return Failure_NotFound(sessionId);

        if (state.ExecutorIfCreated is not { } executor || !executor.TryGet(sourceInstanceId, out var source) || source is null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Source instance '{sourceInstanceId}' not found.",
                SessionId: sessionId,
                Affordances: ["create_instance", "list_instances"]);

        if (!executor.TryGet(targetInstanceId, out var target) || target is null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Target instance '{targetInstanceId}' not found.",
                SessionId: sessionId,
                Affordances: ["create_instance", "list_instances"]);

        // Validate relationship exists in domain model and entity ends match.
        // Relationship identity is (source entity, name); the instances disambiguate
        // a name declared on multiple source entities.
        var relationship = (state.LatestAnalysis?.GetAllRelationships(state.Domain) ?? [])
            .FirstOrDefault(r => string.Equals(r.Name, relationshipName, StringComparison.Ordinal)
                && (string.Equals(r.Source.TypeName, source.EntityName, StringComparison.Ordinal)
                    || string.Equals(r.Target.TypeName, source.EntityName, StringComparison.Ordinal)));
        if (relationship is null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Relationship '{relationshipName}' not found in domain '{state.Domain.Name}'. " +
                    $"Available: {string.Join(", ", (state.LatestAnalysis?.GetAllRelationships(state.Domain) ?? []).Select(r => r.Name))}.",
                SessionId: sessionId,
                Affordances: ["get_relationships"]);

        var sourceEntityName = source.EntityName;
        var targetEntityName = target.EntityName;
        var sourceMatch = string.Equals(relationship.Source.TypeName, sourceEntityName, StringComparison.Ordinal);
        var targetMatch = string.Equals(relationship.Target.TypeName, targetEntityName, StringComparison.Ordinal);
        if (!sourceMatch || !targetMatch) {
            var revSourceMatch = string.Equals(relationship.Source.TypeName, targetEntityName, StringComparison.Ordinal);
            var revTargetMatch = string.Equals(relationship.Target.TypeName, sourceEntityName, StringComparison.Ordinal);
            if (revSourceMatch && revTargetMatch)
                return new DomainToolResponse(
                    Success: false,
                    Message: $"Relationship '{relationshipName}' connects '{relationship.Source.TypeName}' → '{relationship.Target.TypeName}', " +
                        $"but the source/target instance IDs are reversed. " +
                        $"Pass source instance (entity '{relationship.Source.TypeName}') first, then target (entity '{relationship.Target.TypeName}').",
                    SessionId: sessionId,
                    Affordances: ["get_relationships", "get_entity_detail"]);

            return new DomainToolResponse(
                Success: false,
                Message: $"Relationship '{relationshipName}' connects '{relationship.Source.TypeName}' → '{relationship.Target.TypeName}', " +
                    $"but the provided instances are of types '{sourceEntityName}' and '{targetEntityName}'.",
                SessionId: sessionId,
                Affordances: ["get_relationships", "get_entity_detail"]);
        }

        // Fail-closed: link must exist to unlink
        if (!executor.IsLinked(relationshipName, source, target))
            return new DomainToolResponse(
                Success: false,
                Message: $"No link found between '{sourceInstanceId}' and '{targetInstanceId}' via '{relationshipName}'. " +
                    $"Use link_instances to create the link first.",
                SessionId: sessionId,
                Affordances: ["link_instances", "get_relationships"]);

        ModuleOutcome unlinked = executor.Unlink(relationshipName, source, target);
        if (!unlinked.Succeeded)
            return new DomainToolResponse(
                Success: false,
                Message: $"Failed to unlink instances: {unlinked.Error}",
                SessionId: sessionId,
                Data: unlinked.Failure is { } failure ? new { failure = FailureData.From(failure) } : null,
                Affordances: ["get_relationships", "get_entity_detail"]);

        return new DomainToolResponse(
            Success: true,
            Message: $"Unlinked '{sourceInstanceId}' -/→ '{targetInstanceId}' via '{relationshipName}'.",
            SessionId: sessionId,
            Data: new { sourceInstanceId, relationshipName, targetInstanceId },
            Affordances: ["link_instances", "evaluate_policy", "invoke_action", "list_instances", "unlink_instances"]);
    }

    // ── RT.3: get_instance ─────────────────────────────────────

    /// <summary>
    /// Returns a full snapshot of a runtime instance: current stage, all property values,
    /// and the number of children currently linked through owned relationships.
    /// </summary>
    public DomainToolResponse GetInstance(
        [Description("Session ID")] string sessionId,
        [Description("Instance ID returned by create_instance")] string instanceId) {
        if (!store.TryGet(sessionId, out var state))
            return Failure_NotFound(sessionId);

        if (state.ExecutorIfCreated is not { } executor
            || !executor.TryGet(instanceId, out var instance) || instance is null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Instance '{instanceId}' not found.",
                SessionId: sessionId,
                Affordances: ["create_instance", "list_instances"]);

        var snapshot = BuildSnapshot(state, instance, executor.OwnedChildCount(instance));

        // Navigation links come from the bag's relationship fields, per relationship.
        var navs = new List<NavigationLinkData>();
        var entityName = instance.EntityName;
        foreach (var rel in state.LatestAnalysis?.GetAllRelationships(state.Domain) ?? []) {
            var isSource = string.Equals(rel.Source.TypeName, entityName, StringComparison.Ordinal);
            var isTarget = string.Equals(rel.Target.TypeName, entityName, StringComparison.Ordinal);
            if (!isSource && !isTarget) continue;

            // Same relationship name can exist on two sources (Enrollment.section
            // and WaitOffer.section). Scope peers to this relationship's types.
            var ids = (isSource
                    ? executor.LinkedTargets(rel.Name, instance)
                        .Where(peer => string.Equals(peer.EntityName, rel.Target.TypeName, StringComparison.Ordinal))
                    : executor.LinkedSources(rel.Name, instance)
                        .Where(peer => string.Equals(peer.EntityName, rel.Source.TypeName, StringComparison.Ordinal)))
                .Select(peer => peer.Id)
                .ToList();
            if (ids.Count == 0) continue;
            navs.Add(new NavigationLinkData(rel.Name, isSource ? "source→target" : "target→source", ids));
        }

        snapshot = snapshot with { NavigationLinks = navs };

        return new DomainToolResponse(
            Success: true,
            Message: $"Instance '{instanceId}' of '{instance.EntityName}', stage: '{RenderStage(StageOf(state, instance))}'.",
            SessionId: sessionId,
            Data: new { instance = snapshot },
            Affordances: ["invoke_action", "list_instances", "create_instance"]);
    }

    // ── RT.4: list_instances ───────────────────────────────────

    /// <summary>
    /// Lists all runtime instances in the session, optionally filtered by entity name.
    /// Returns summary data: instance ID, entity name, current stage, and property count.
    /// </summary>
    public DomainToolResponse ListInstances(
        [Description("Session ID")] string sessionId,
        [Description("Optional entity name filter — only list instances of this entity type")] string? entityName = null) {
        if (!store.TryGet(sessionId, out var state))
            return Failure_NotFound(sessionId);

        var summaries = new List<InstanceSummaryData>();
        foreach (var instance in state.ExecutorIfCreated?.Instances ?? []) {
            if (entityName is not null &&
                !string.Equals(instance.EntityName, entityName, StringComparison.Ordinal))
                continue;
            summaries.Add(new InstanceSummaryData(instance.Id, instance.EntityName,
                RenderStage(StageOf(state, instance)), SnapshotEntries(state, instance, state.ExecutorIfCreated).Count));
        }

        return new DomainToolResponse(
            Success: true,
            Message: $"Found {summaries.Count} instance(s).",
            SessionId: sessionId,
            Data: new { instances = summaries, count = summaries.Count },
            Affordances: summaries.Count > 0
                ? ["get_instance", "invoke_action", "create_instance"]
                : ["create_instance"]);
    }

    // ── RT.5: invoke_action ─────────────────────────────────────

    /// <summary>
    /// Calls an action on a runtime instance. The action is resolved from the
    /// current stage (stage-scoped actions) or entity-level actions.
    ///
    /// The action pipeline: resolves action → evaluates guard policies →
    /// executes effects (transition, assign, create, create-in, invoke, for-invoke, if).
    /// Linking existing instances is <c>link_instances</c> / <c>unlink_instances</c>,
    /// not an action effect.
    ///
    /// On success, returns the new stage (if a transition occurred). On failure,
    /// returns which guard policies blocked the action or why the action was not found.
    ///
    /// Stage subscription fan-out happens automatically when a transition occurs:
    /// linked subscriber instances see the transition and their subscription
    /// effects are executed.
    /// </summary>
    public DomainToolResponse InvokeAction(
        [Description("Session ID")] string sessionId,
        [Description("Instance ID returned by create_instance")] string instanceId,
        [Description("Name of the action to invoke")] string actionName,
        [Description("Optional JSON object of action parameter values, " +
            "e.g. {\"amount\":100,\"reason\":\"urgent\"}")]
        string? argsJson = null,
        [Description("Optional host-supplied principal for this operation.")] Principal? principal = null) =>
        InvokeAction(sessionId, instanceId, actionName, argsJson, aliases: null, namesResult: false, principal);

    /// <summary>
    /// <see cref="InvokeAction(string, string, string, string?)"/>, with a scenario's step aliases: a
    /// string value for an entity-typed parameter that names an alias is the instance that alias was
    /// given to. A Text parameter keeps its text, so only the entity-typed slot resolves (#500).
    /// <paramref name="namesResult"/> says the caller names the returned instance: only an action declared
    /// <c>-&gt; Entity</c> returns one, and exactly one, so any other action is refused before it runs.
    /// </summary>
    internal DomainToolResponse InvokeAction(
        string sessionId, string instanceId, string actionName, string? argsJson,
        IReadOnlyDictionary<string, string>? aliases, bool namesResult = false, Principal? principal = null) {
        if (!store.TryGet(sessionId, out var state))
            return Failure_NotFound(sessionId);

        if (state.ExecutorIfCreated is not { } executor
            || !executor.TryGet(instanceId, out var instance) || instance is null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Instance '{instanceId}' not found.",
                SessionId: sessionId,
                Affordances: ["create_instance", "list_instances"]);

        // Parse action args JSON
        Dictionary<string, object?>? args = null;
        if (!string.IsNullOrWhiteSpace(argsJson)) {
            try {
                var parsed = System.Text.Json.JsonSerializer
                    .Deserialize<Dictionary<string, JsonElement>>(argsJson);
                if (parsed is not null) {
                    args = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (key, je) in parsed) {
                        switch (TryJsonElementToValue(je)) {
                            case ConvertedJsonValue converted:
                                args[key] = converted.Value;
                                break;
                            case UnrepresentableJsonNumber invalid:
                                return new DomainToolResponse(
                                    Success: false,
                                    Message: $"Invalid args JSON: {invalid.Message}",
                                    SessionId: sessionId,
                                    Affordances: ["get_instance"]);
                        }
                    }
                }
            }
            catch (Exception ex) {
                return new DomainToolResponse(
                    Success: false,
                    Message: $"Invalid args JSON: {ex.Message}",
                    SessionId: sessionId,
                    Affordances: ["get_instance"]);
            }
        }

        // Entity-typed arguments are instance ids; the executor resolves them to the
        // registered dictionaries, and the module body owns guards, stage and effects.
        // The action the module runs is the one for the stage the instance is in now; a
        // transition changes the stage, so capture it before the invoke.
        var stageBefore = StageOf(state, instance);
        var action = ResolveAction(state, instance, stageBefore, actionName);
        if (namesResult && action is { Result.Members.Count: 0 }) {
            var message = $"Action '{actionName}' returns no instance, so 'as' has nothing to name. Nothing ran. "
                + "Declare what it creates with '-> Entity', or drop 'as' and find the instance with list.";
            return new DomainToolResponse(
                Success: false,
                Message: message,
                SessionId: sessionId,
                Data: new {
                    invokeActionResult = new InvokeActionResultData(
                        actionName, Succeeded: false, NewStage: null, FailedGuards: null, ErrorMessage: message,
                        Failure: FailureData.Argument($"{instance.EntityName}.{actionName}", message)),
                },
                Affordances: ["get_instance", "list_instances"]);
        }
        if (args is { Count: > 0 } && aliases is { Count: > 0 } && action is not null) {
            foreach (var key in args.Keys.ToList()) {
                var parameter = action.Parameters.FirstOrDefault(p =>
                    string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase));
                if (parameter is null
                    || !state.Domain.Types.OfType<Entity>().Any(e =>
                        string.Equals(e.Name, parameter.Type.TypeName, StringComparison.Ordinal)))
                    continue;
                if (args[key] is string given && aliases.TryGetValue(given, out var resolved))
                    args[key] = resolved;
            }
        }

        // The executor returns caller-input refusals (unknown action, missing or unknown argument,
        // wrong type) as the outcome's failure; this catch is the BOUNDARY where the module's own
        // body throws its refusal (and where the run's depth guard stops).
        ModuleOutcome outcome;
        try {
            outcome = executor.Invoke(instance, actionName, args, principal);
        }
        catch (Exception ex) when (ex is ConstraintFailureException or VmStackOverflowException) {
            return new DomainToolResponse(
                Success: false,
                Message: $"Action execution failed: {ex.Message}",
                SessionId: sessionId,
                Data: new { actionName, error = ex.Message },
                Affordances: ["get_instance", "list_instances"]);
        }

        var returnedType = action?.Result.Members.Count > 0 ? action.Result.Members[0].Type.TypeName : null;
        var errorMessage = outcome.Error;
        IReadOnlyList<string>? failedGuards = outcome.FailedGuards;
        var succeeded = outcome.Succeeded;
        if (succeeded && returnedType is not null && outcome.Instance is null) {
            succeeded = false;
            errorMessage = $"Action '{actionName}' declared return type '{returnedType}' but no create/create-in " +
                "produced an instance of that type during this invoke.";
        }

        var returnInstanceId = succeeded ? outcome.Instance?.Id : null;
        var returnTypeName = succeeded ? outcome.Instance?.EntityName ?? returnedType : returnedType;
        var newStage = succeeded ? StageOf(state, instance) : null;
        var resultData = new InvokeActionResultData(
            ActionName: actionName,
            Succeeded: succeeded,
            NewStage: newStage,
            FailedGuards: failedGuards is { Count: > 0 } ? failedGuards : null,
            ErrorMessage: errorMessage,
            ReturnTypeName: returnTypeName,
            ReturnInstanceId: returnInstanceId,
            Failure: outcome.Failure is { } outcomeFailure ? FailureData.From(outcomeFailure) : null
        );

        var successMessage = succeeded
            ? returnInstanceId is not null
                ? $"Action '{actionName}' succeeded. Returned '{returnTypeName}' as instance '{returnInstanceId}'. New stage: '{newStage ?? "(unchanged)"}'."
                : $"Action '{actionName}' succeeded. New stage: '{newStage ?? "(unchanged)"}'."
            : (errorMessage ?? $"Action '{actionName}' blocked by guards: {string.Join(", ", failedGuards ?? [])}");

        return new DomainToolResponse(
            Success: succeeded,
            Message: successMessage,
            SessionId: sessionId,
            Data: new { invokeActionResult = resultData },
            Affordances: ["get_instance", "list_instances", "create_instance"]);
    }

    /// <summary>
    /// Resolves through the analysis door, which is stage-aware (a stage's own action wins,
    /// then the entity's). When the door has no action for the stage, there is none: borrowing
    /// a same-named action from a sibling stage would report its guards and return type.
    /// </summary>
    private static Poly.DomainModeling.Ontology.Action? ResolveAction(
        McpSessionState state, ModuleInstance instance, string? stageBefore, string actionName) {
        if (EntityOf(state, instance) is not { } entity)
            return null;
        return state.ExecutionAnalysis.TryResolveAction(state.Domain, entity, stageBefore, actionName, out var resolved)
            ? resolved
            : null;
    }
}