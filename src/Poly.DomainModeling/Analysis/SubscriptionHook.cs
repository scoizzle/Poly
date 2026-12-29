using System.Globalization;
using System.Text;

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
    IReadOnlyList<SubscriptionHookField> CarriedFields);

/// <summary>
/// Shared naming rules for subscription hook interfaces, parameters, and generated consumer
/// handler methods. Lowering and the product host both call these, so emitted names never drift.
/// </summary>
public static class SubscriptionHookFacts {
    public const string HandlerMethodName = "Handle";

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

    public static string InterfaceName(SubscriptionHook hook) {
        ArgumentNullException.ThrowIfNull(hook);
        return "I" + Sanitize(hook.SubscriptionId) + "Subscriber";
    }

    public static string HandlerParameterName(SubscriptionHook hook) {
        ArgumentNullException.ThrowIfNull(hook);
        return "__sub_" + Sanitize(hook.SubscriptionId);
    }

    public static string ConsumerActionMethodName(string subscriptionId) =>
        "__Subscription_" + Sanitize(subscriptionId) + "Async";

    public static string ApplyMethodName(string subscriptionId) =>
        "__ApplySubscription_" + Sanitize(subscriptionId);

    public static string CarriedParameterName(int index) =>
        "carried" + index.ToString(CultureInfo.InvariantCulture);
}
