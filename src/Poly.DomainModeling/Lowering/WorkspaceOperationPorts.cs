using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// The compiled <c>I&lt;Owner&gt;Operations</c> port parameters a workspace domain threads through its
/// bound actions (#1576, #1588, #1564) instead of declaring mutable entity properties. One computation feeds
/// the lowered method signatures and the per-method deterministic parameter names.
/// </summary>
public static class WorkspaceOperationPorts {
    /// <summary>Port property name by (entity, contract) for every bound workspace operation.</summary>
    public static IReadOnlyDictionary<(string Entity, string Contract), string> PortNames(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var names = new Dictionary<(string Entity, string Contract), string>();
        if (!DomainAccess.WorkspaceDomainApi(domain))
            return names;
        foreach (var binding in domain.ContractBindings.OrderBy(b => b.Name, StringComparer.Ordinal)) {
            var contract = domain.ImportedContracts.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, binding.ContractName, StringComparison.Ordinal));
            if (contract is null)
                continue;
            var endpoint = contract.Endpoints.FirstOrDefault(candidate =>
                candidate.Kind is ContractEndpointKind.Operation
                && (string.Equals(candidate.Name, binding.EndpointName, StringComparison.Ordinal)
                    || string.Equals(candidate.SourceName ?? candidate.Name, binding.EndpointName, StringComparison.Ordinal)));
            if (endpoint is null)
                continue;
            var target = FindAction(domain, binding.ActionName);
            if (target is null)
                continue;
            var (entity, _) = target.Value;
            var key = (entity.Name, contract.Name);
            if (!names.TryGetValue(key, out var portName)) {
                portName = $"{contract.Name}Operations";
                var entityNames = DirectRelationshipFacts.GetProperties(domain, entity)
                    .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                while (entityNames.Contains(portName))
                    portName += "Port";
                names[key] = portName;
            }
        }
        return names;
    }

    /// <summary>The port property names for one entity, in deterministic order.</summary>
    public static IReadOnlyList<string> ForEntity(Domain domain, string entityName) =>
        [.. PortNames(domain)
            .Where(pair => string.Equals(pair.Key.Entity, entityName, StringComparison.Ordinal))
            .Select(pair => pair.Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)];

    internal static string UniqueParameterName(string baseName, IReadOnlySet<string> reserved, string suffix) {
        var name = baseName;
        while (reserved.Contains(name) || name is "db")
            name += suffix;
        return name;
    }

    internal static (Entity Entity, Action Action)? FindAction(Domain domain, string actionName) {
        foreach (var entity in domain.Types.OfType<Entity>().OrderBy(candidate => candidate.Name, StringComparer.Ordinal)) {
            var action = entity.Actions.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, actionName, StringComparison.Ordinal));
            if (action is not null)
                return (entity, action);
            foreach (var stage in entity.Stages) {
                action = stage.Actions.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, actionName, StringComparison.Ordinal));
                if (action is not null)
                    return (entity, action);
            }
        }
        return null;
    }
}
