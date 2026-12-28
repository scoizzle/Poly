using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// The shared convention for workspace internal event-propagation DTOs and the internal event
/// action variant a subscriber runs with only the carried payload fields guarded.
/// </summary>
public static class InternalEventFacts {
    /// <summary>The namespace of the generated internal propagation DTO records.</summary>
    public const string Namespace = "Poly.Generated.Internal";

    /// <summary>The deterministic internal DTO record name for one consumer event binding.</summary>
    public static string InternalEventTypeName(Domain consumerDomain, ContractBinding binding) {
        ArgumentNullException.ThrowIfNull(consumerDomain);
        ArgumentNullException.ThrowIfNull(binding);
        return $"{consumerDomain.Name}{binding.Name}InternalEvent";
    }

    /// <summary>
    /// The entity method name of the internal event action variant. It has the same signature and
    /// body as the authored action, but value-payload member guards run only for carried fields.
    /// </summary>
    public static string EntityActionMethodName(string actionName) {
        ArgumentException.ThrowIfNullOrEmpty(actionName);
        return "__InternalEvent" + actionName;
    }

    /// <summary>
    /// The payload member names carried by an internal DTO: each field's producer source name and
    /// its local consumer domain name, so value-payload guard filtering accepts either spelling.
    /// </summary>
    public static IReadOnlySet<string> CarriedPayloadFieldNames(ContractEventSubscriberPlan plan) {
        ArgumentNullException.ThrowIfNull(plan);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in plan.Fields) {
            names.Add(field.SourceMemberName);
            names.Add(field.DomainName);
        }
        return names;
    }

    /// <summary>
    /// Resolves the subscriber plan of an entity action bound to a contract event, or null when
    /// the action has no event binding.
    /// </summary>
    public static ContractEventSubscriberPlan? SubscriberPlanForAction(
        Domain domain, Entity entity, string actionName, IReadOnlyList<Action> variants) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentException.ThrowIfNullOrEmpty(actionName);
        ArgumentNullException.ThrowIfNull(variants);
        foreach (var binding in domain.ContractBindings) {
            if (!string.Equals(binding.ActionName, actionName, StringComparison.Ordinal))
                continue;
            var contract = domain.ImportedContracts.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, binding.ContractName, StringComparison.Ordinal));
            if (contract is null)
                continue;
            var endpoint = contract.Endpoints.FirstOrDefault(candidate =>
                candidate.Kind == ContractEndpointKind.Event
                && (string.Equals(candidate.Name, binding.EndpointName, StringComparison.Ordinal)
                    || string.Equals(candidate.SourceName ?? candidate.Name, binding.EndpointName, StringComparison.Ordinal)));
            if (endpoint is null)
                continue;
            var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, variants);
            if (!plan.IsStateless && (plan.Relationship is null || plan.RelationshipError is not null)) {
                throw new InvalidOperationException(
                    $"Event binding '{binding.Name}' on domain '{domain.Name}' does not resolve a direct relationship for stateful action '{entity.Name}.{actionName}'; analysis must reject it before lowering.");
            }
            return plan;
        }
        return null;
    }
}
