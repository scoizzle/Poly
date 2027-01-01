using System.Globalization;
using System.Text;

using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Analysis;

/// <summary>One carried producer field on a subscription hook interface.</summary>
/// <param name="Name">The producer entity field name.</param>
/// <param name="TypeName">The DSL type name of the field.</param>
/// <param name="IsEnum">True when the field's DSL type is an enum.</param>
/// <param name="IsOptional">True when the producer property is optional.</param>
public sealed record SubscriptionHookField(
    string Name,
    string TypeName,
    bool IsEnum = false,
    bool IsOptional = false);

/// <summary>
/// One producer-side subscription callback: the producer observable that fires and the consumer
/// metadata and carried fields the producer hands to its handler. The workspace composes these
/// from <see cref="SubscriptionPlanEntry"/> facts after analysis and passes them through
/// <see cref="Compile.SessionOptions.SubscriptionHooks"/>.
/// </summary>
public sealed record SubscriptionHook(
    string SubscriptionId,
    string ConsumerDomainName,
    string ConsumerEntityName,
    string? ConsumerStageName,
    string RelationshipName,
    string ProducerDomainName,
    string ProducerEntityName,
    SubscriptionObservableKind ObservableKind,
    string ObservableName,
    string ProducerKeyPropertyName,
    IReadOnlyList<SubscriptionHookField> CarriedFields) {
    /// <summary>True when this subscription's commit group crosses a storage boundary and must be delivered through the outbox relay.</summary>
    public bool IsBoundary { get; init; }

    /// <summary>Why the commit group crosses a storage boundary, when <see cref="IsBoundary"/> is true.</summary>
    public string? BoundaryReason { get; init; }

    /// <summary>
    /// True when the consumer handler reads <c>actor</c> (#1504 slice 7): the producer hands its
    /// operation principal to the handler, which runs synchronously in the same operation.
    /// </summary>
    public bool CarriesPrincipal { get; init; }

    /// <summary>The collision-safe readable stem allocated for this subscription by the workspace compiler.</summary>
    public string GeneratedName { get; init; } = "";
}

/// <summary>
/// Shared naming rules for subscription hook interfaces, parameters, and generated consumer
/// handler methods. Lowering and the product host both call these, so emitted names never drift.
/// </summary>
public static class SubscriptionHookFacts {
    public const string HandlerMethodName = "HandleAsync";

    /// <summary>A deterministic C# identifier fragment: non-alphanumeric runs become one underscore,
    /// and a leading digit is prefixed with an underscore.</summary>
    public static string Sanitize(string value) {
        ArgumentNullException.ThrowIfNull(value);
        var builder = new StringBuilder(value.Length + 1);
        var previousUnderscore = false;
        foreach (var character in value) {
            if (char.IsAsciiLetterOrDigit(character)) {
                builder.Append(character);
                previousUnderscore = false;
            }
            else if (!previousUnderscore) {
                builder.Append('_');
                previousUnderscore = true;
            }
        }
        var sanitized = builder.ToString();
        if (sanitized.Length == 0)
            return "_";
        return char.IsAsciiDigit(sanitized[0]) ? "_" + sanitized : sanitized;
    }

    /// <summary>
    /// The readable PascalCase base name for a subscription, derived from its consumer entity,
    /// consumer stage, relationship, observable and duplicate occurrence. Tokens are never
    /// separated with underscores; a leading digit is prefixed with <c>N</c>.
    /// </summary>
    public static string BaseName(SubscriptionHook hook) {
        ArgumentNullException.ThrowIfNull(hook);
        return BaseName(
            hook.SubscriptionId,
            hook.ConsumerEntityName,
            hook.ConsumerStageName,
            hook.RelationshipName,
            hook.ObservableName);
    }

    /// <summary>The readable PascalCase base name for a subscription plan entry.</summary>
    public static string BaseName(SubscriptionPlanEntry entry) {
        ArgumentNullException.ThrowIfNull(entry);
        return BaseName(
            entry.SubscriptionId,
            entry.ConsumerEntityName,
            entry.ConsumerStageName,
            entry.RelationshipName,
            entry.ObservableName);
    }

    private static string BaseName(
        string subscriptionId,
        string consumerEntityName,
        string? consumerStageName,
        string relationshipName,
        string observableName) {
        var builder = new StringBuilder();
        AppendToken(builder, consumerEntityName);
        if (!string.IsNullOrEmpty(consumerStageName)
            && !string.Equals(consumerStageName, "-", StringComparison.Ordinal))
            AppendToken(builder, consumerStageName);
        AppendToken(builder, relationshipName);
        AppendToken(builder, observableName);
        if (Occurrence(subscriptionId) is var occurrence and > 1)
            builder.Append(occurrence.ToString(CultureInfo.InvariantCulture));
        return builder.ToString();
    }

    private static void AppendToken(StringBuilder builder, string value) {
        var token = ReadableToken(value);
        if (token.Length == 0)
            return;
        builder.Append(token);
    }

    private static string ReadableToken(string value) {
        ArgumentNullException.ThrowIfNull(value);
        var builder = new StringBuilder(value.Length);
        var startOfSegment = true;
        foreach (var character in value) {
            if (!char.IsAsciiLetterOrDigit(character)) {
                startOfSegment = true;
                continue;
            }
            builder.Append(startOfSegment ? char.ToUpperInvariant(character) : character);
            startOfSegment = false;
        }
        if (builder.Length == 0)
            return "";
        return char.IsAsciiDigit(builder[0]) ? "N" + builder : builder.ToString();
    }

    private static int Occurrence(string subscriptionId) {
        if (string.IsNullOrEmpty(subscriptionId))
            return 1;
        var marker = subscriptionId.LastIndexOf('#');
        if (marker < 0 || marker == subscriptionId.Length - 1)
            return 1;
        return int.TryParse(
            subscriptionId.AsSpan(marker + 1),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var occurrence) && occurrence > 0
            ? occurrence
            : 1;
    }

    private static string BaseNameFromSubscriptionId(string subscriptionId) {
        ArgumentNullException.ThrowIfNull(subscriptionId);
        var body = subscriptionId.StartsWith("sub:", StringComparison.Ordinal)
            ? subscriptionId[4..]
            : subscriptionId;
        var hash = body.LastIndexOf('#');
        var occurrence = 1;
        if (hash >= 0) {
            if (int.TryParse(body.AsSpan(hash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                && parsed > 0)
                occurrence = parsed;
            body = body[..hash];
        }
        var parts = body.Split('.', StringSplitOptions.None);
        if (parts.Length >= 6) {
            var builder = new StringBuilder();
            AppendToken(builder, parts[1]);
            if (!string.Equals(parts[2], "-", StringComparison.Ordinal))
                AppendToken(builder, parts[2]);
            AppendToken(builder, parts[3]);
            AppendToken(builder, parts[5]);
            if (occurrence > 1)
                builder.Append(occurrence.ToString(CultureInfo.InvariantCulture));
            if (builder.Length > 0)
                return builder.ToString();
        }
        return ReadableToken(subscriptionId);
    }

    internal static string ResolveName(SubscriptionHook hook) =>
        string.IsNullOrEmpty(hook.GeneratedName) ? BaseName(hook) : hook.GeneratedName;

    public static string InterfaceName(SubscriptionHook hook) {
        ArgumentNullException.ThrowIfNull(hook);
        return "I" + ResolveName(hook) + "Subscriber";
    }

    public static string HandlerParameterName(SubscriptionHook hook) {
        ArgumentNullException.ThrowIfNull(hook);
        return DomainTypeMapping.ToCamelCase(ResolveName(hook) + "Subscriber");
    }

    /// <summary>The consumer <c>Actions</c> handler method name for a subscription id.</summary>
    public static string ConsumerActionMethodName(string subscriptionId) =>
        "Apply" + BaseNameFromSubscriptionId(subscriptionId) + "Async";

    /// <summary>The lowered consumer entity apply method name for a subscription id.</summary>
    public static string ApplyMethodName(string subscriptionId) =>
        "Apply" + BaseNameFromSubscriptionId(subscriptionId);

    /// <summary>The lowered consumer entity apply method name, collision-safe with authored entity members.</summary>
    public static string ApplyMethodName(
        Entity entity,
        Domain? domain,
        IEnumerable<SubscriptionPlanEntry> allEntries,
        SubscriptionPlanEntry entry) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(allEntries);
        ArgumentNullException.ThrowIfNull(entry);
        return "Apply" + AllocateStems(entity, domain, allEntries)[entry.SubscriptionId];
    }

    /// <summary>The consumer Actions handler method name, collision-safe with authored entity/action members.</summary>
    public static string ConsumerActionMethodName(
        Entity entity,
        Domain? domain,
        IEnumerable<SubscriptionPlanEntry> allEntries,
        SubscriptionPlanEntry entry) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(allEntries);
        ArgumentNullException.ThrowIfNull(entry);
        return "Apply" + AllocateStems(entity, domain, allEntries)[entry.SubscriptionId] + "Async";
    }

    /// <summary>
    /// Allocates deterministic, readable, collision-safe stems for every subscription plan entry
    /// of one consumer entity, reserving authored entity/action member names and earlier stems.
    /// </summary>
    public static IReadOnlyDictionary<string, string> AllocateStems(
        Entity entity,
        Domain? domain,
        IEnumerable<SubscriptionPlanEntry> allEntries) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(allEntries);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scope in NameScopes.ForEntity(entity)) {
            if (scope.MemberIdentity.Length > 0)
                used.Add(scope.MemberIdentity);
            if (scope.ParameterIdentity is { Length: > 0 } parameter)
                used.Add(parameter);
        }
        foreach (var row in ReservedNames.ForEntity(entity, domain))
            used.Add(row.Name);
        foreach (var property in entity.Properties) {
            used.Add(property.Name);
            used.Add(DomainTypeMapping.ToPascalCase(property.Name));
        }
        foreach (var navigation in entity.Navigations) {
            used.Add(navigation.Name);
            used.Add(DomainTypeMapping.ToPascalCase(navigation.Name));
        }
        var actions = entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions)).ToList();
        foreach (var action in actions) {
            used.Add(action.Name);
            var pascalAction = DomainTypeMapping.ToPascalCase(action.Name);
            used.Add(pascalAction + "Async");
            used.Add(pascalAction + "ByKeyAsync");
        }
        foreach (var stage in entity.Stages)
            foreach (var action in stage.Actions)
                used.Add(action.Name);
        var policies = entity.Policies
            .Concat(entity.Stages.SelectMany(stage => stage.Policies))
            .Concat(actions.SelectMany(action => action.Policies));
        foreach (var policy in policies) {
            used.Add(policy.Name);
            var pascalPolicy = DomainTypeMapping.ToPascalCase(policy.Name);
            used.Add(pascalPolicy + "Async");
            used.Add(pascalPolicy + "ByKeyAsync");
        }
        used.Add("CreateAsync");
        used.Add($"Create{entity.Name}Async");

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in allEntries.OrderBy(candidate => candidate.SubscriptionId, StringComparer.Ordinal)) {
            var baseName = BaseName(entry);
            var candidate = baseName;
            for (var suffix = 2; ; suffix++) {
                var applyName = "Apply" + candidate;
                var handlerName = applyName + "Async";
                if (!used.Contains(applyName) && !used.Contains(handlerName)) {
                    used.Add(applyName);
                    used.Add(handlerName);
                    result[entry.SubscriptionId] = candidate;
                    break;
                }
                candidate = baseName + suffix.ToString(CultureInfo.InvariantCulture);
            }
        }
        return result;
    }

    public static string CarriedParameterName(int index) =>
        "carried" + index.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Shared neutral facts for the generated producer-side subscription outbox row and its table.
/// A boundary subscription commits an outbox row in the producer's own transaction; the Host
/// drains it into the consumer domain in a separate transaction.
/// </summary>
public static class SubscriptionOutboxFacts {
    /// <summary>The generated outbox entity class name.</summary>
    public const string EntityName = "SubscriptionOutboxEntry";

    /// <summary>The generated outbox entity file name inside a producer domain project.</summary>
    public const string EntityFileName = "SubscriptionOutboxEntry.cs";

    /// <summary>The outbox table name.</summary>
    public const string TableName = "SubscriptionOutbox";

    /// <summary>The outbox DbSet name on the producer DbContext.</summary>
    public const string DbSetName = "SubscriptionOutbox";

    /// <summary>Maximum outbox delivery hop; a row past this hop is dead-lettered loudly.</summary>
    public const int HopLimit = 64;

    /// <summary>Maximum pending outbox rows loaded and attempted in one bounded drain query.</summary>
    public const int DrainBatchSize = 100;

    /// <summary>Maximum delivery attempts before a pending row is dead-lettered and its producer key released.</summary>
    public const int MaxAttempts = 10;

    /// <summary>The generated consumer-side receipt entity class name.</summary>
    public const string InboxEntityName = "SubscriptionInboxEntry";

    /// <summary>The generated consumer-side receipt entity file name inside a consumer domain project.</summary>
    public const string InboxEntityFileName = "SubscriptionInboxEntry.cs";

    /// <summary>The consumer-side receipt table name.</summary>
    public const string InboxTableName = "SubscriptionInbox";

    /// <summary>The consumer-side receipt DbSet name on the consumer DbContext.</summary>
    public const string InboxDbSetName = "SubscriptionInbox";

    public const string SubscriptionIdProperty = "SubscriptionId";
    public const string ConsumerDomainProperty = "ConsumerDomain";
    public const string ConsumerEntityProperty = "ConsumerEntity";
    public const string ConsumerStageProperty = "ConsumerStage";
    public const string RelationshipNameProperty = "RelationshipName";
    public const string ProducerEntityProperty = "ProducerEntity";
    public const string ProducerKeyProperty = "ProducerKey";
    public const string ProducerVersionProperty = "ProducerVersion";
    public const string IdempotencyKeyProperty = "IdempotencyKey";
    public const string CarriedFieldsJsonProperty = "CarriedFieldsJson";
    public const string HopProperty = "Hop";
    public const string DeliveredProperty = "Delivered";
    public const string DeadLetteredProperty = "DeadLettered";
    public const string AttemptsProperty = "Attempts";
    public const string LastErrorProperty = "LastError";

    /// <summary>
    /// Deterministic idempotency key for one producer change, matching <c>KeyCodec.Canonical</c>
    /// and the workspace simulator's fact identity (<c>producerDomainId, subscriptionId,
    /// producerEntity, producerKey, producerVersion</c>).
    /// </summary>
    public static string IdempotencyKey(
        string producerDomainId,
        string subscriptionId,
        string producerEntity,
        string producerKey,
        long producerVersion) {
        ArgumentNullException.ThrowIfNull(producerDomainId);
        ArgumentNullException.ThrowIfNull(subscriptionId);
        ArgumentNullException.ThrowIfNull(producerEntity);
        ArgumentNullException.ThrowIfNull(producerKey);
        var builder = new StringBuilder();
        AppendCanonical(builder, producerDomainId.ToLowerInvariant());
        AppendCanonical(builder, subscriptionId);
        AppendCanonical(builder, producerEntity);
        AppendCanonical(builder, producerKey);
        AppendCanonical(builder, producerVersion);
        return builder.ToString();
    }

    private static void AppendCanonical(StringBuilder builder, object? part) {
        if (part is null) {
            builder.Append('~');
            return;
        }
        var text = part is string value
            ? value
            : Convert.ToString(part, CultureInfo.InvariantCulture) ?? string.Empty;
        builder.Append(text.Length.ToString(CultureInfo.InvariantCulture));
        builder.Append(':');
        builder.Append(text);
    }
}
