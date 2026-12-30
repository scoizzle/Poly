using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Interpretation;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (StandaloneHost) — explicit fail-closed access composition for the
// per-domain Program.cs host. The workspace Host wires real adapters; a standalone domain
// host has no producer database, so it registers a generated unavailable access port whose
// calls answer MissingHandler instead of leaving the required constructor port null.
public sealed partial class MinimalApiGenerator {
    private sealed record StandaloneAccessPort(
        string InterfaceName,
        string UnavailableTypeName,
        TypeDefinitionNode Type);

    private IReadOnlyList<StandaloneAccessPort> BuildStandaloneAccessPorts() {
        var referenced = CrossDomainPlan.ReferencedMembers
            .Select(reference => reference.InterfaceName)
            .ToHashSet(StringComparer.Ordinal);
        if (referenced.Count == 0)
            return [];
        var ports = new List<StandaloneAccessPort>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var contract in _domain.ImportedContracts.OrderBy(contract => contract.Name, StringComparer.Ordinal)) {
            foreach (var surface in contract.EntitySurfaces.OrderBy(surface => surface.Entity, StringComparer.Ordinal)) {
                var key = contract.EntityKeys.FirstOrDefault(candidate =>
                    string.Equals(candidate.Entity, surface.Entity, StringComparison.Ordinal));
                if (key is null)
                    continue;
                var interfaceName = CrossDomainPorts.InterfaceName(contract, surface);
                if (!referenced.Contains(interfaceName) || !seen.Add(interfaceName))
                    continue;
                var stem = interfaceName.Length > 1 && interfaceName[0] == 'I'
                    ? interfaceName[1..]
                    : interfaceName;
                var unavailableName = "Unavailable" + stem;
                ports.Add(new StandaloneAccessPort(
                    interfaceName,
                    unavailableName,
                    BuildUnavailableAccessType(contract, surface, key, interfaceName, unavailableName)));
            }
        }
        return ports;
    }

    private TypeDefinitionNode BuildUnavailableAccessType(
        ImportedContract contract,
        ContractEntitySurface surface,
        ContractEntityKey key,
        string interfaceName,
        string unavailableName) {
        var methods = new List<MethodDefinitionNode>();
        foreach (var action in surface.Actions
            .Where(action => IsContractOwned(contract, action.ResultType)
                && action.Parameters.All(parameter => IsContractOwned(contract, parameter.TypeName)))
            .OrderBy(action => action.Name, StringComparer.Ordinal)) {
            var valueType = action.ResultType is null ? null : ContractTypeNode(action.ResultType);
            methods.Add(UnavailableMethod(
                CrossDomainPorts.ActionAsyncMethodName(action.Name),
                CrossDomainPorts.MethodParameters(key, action.Parameters)
                    .Select(parameter => (parameter.Name, ContractTypeNode(parameter.TypeName))),
                valueType,
                surface.Entity,
                action.Name,
                interfaceName));
        }
        foreach (var field in surface.Fields
            .Where(field => IsContractOwned(contract, field.TypeName))
            .OrderBy(field => field.Name, StringComparer.Ordinal)) {
            Node valueType = ContractTypeNode(field.TypeName);
            if (field.IsOptional)
                valueType = new OptionalTypeReference(valueType);
            methods.Add(UnavailableMethod(
                CrossDomainPorts.FieldAsyncMethodName(field.Name),
                CrossDomainPorts.MethodParameters(key, []).Select(parameter => (parameter.Name, ContractTypeNode(parameter.TypeName))),
                valueType,
                surface.Entity,
                field.Name,
                interfaceName));
        }
        foreach (var policy in surface.Policies.OrderBy(policy => policy, StringComparer.Ordinal)) {
            methods.Add(UnavailableMethod(
                CrossDomainPorts.PolicyAsyncMethodName(policy),
                CrossDomainPorts.MethodParameters(key, []).Select(parameter => (parameter.Name, ContractTypeNode(parameter.TypeName))),
                TypeReference.To(typeof(bool)),
                surface.Entity,
                policy,
                interfaceName));
        }
        return new TypeDefinitionNode(
            unavailableName,
            Interfaces: [new NamedTypeReference(interfaceName)],
            Methods: methods,
            AccessModifier: Poly.Introspection.AccessModifier.Internal) {
            IsSealed = true,
            BlankLineBetweenMembers = true,
        };
    }

    private MethodDefinitionNode UnavailableMethod(
        string methodName,
        IEnumerable<(string Name, Node Type)> parameters,
        Node? resultValueType,
        string entity,
        string member,
        string interfaceName) {
        var resultType = resultValueType is null
            ? new NamedTypeReference("DomainResult", "Poly.Runtime")
            : new NamedTypeReference("DomainResult", "Poly.Runtime", TypeArguments: [resultValueType]);
        var taskType = new NamedTypeReference("Task", TypeArguments: [resultType]);
        var failure = new Invoke(
            new Member(resultType, "Failure"),
            new Invoke(
                new Member(new NamedTypeReference("DomainFailure", "Poly.Runtime"), "MissingHandler"),
                new Constant($"No {interfaceName} is wired for {entity}.{member}."),
                new Constant($"{entity}.{member}")));
        var methodParameters = parameters
            .Select(parameter => new Parameter(parameter.Name, parameter.Type))
            .Append(new Parameter("ct", new NamedTypeReference("CancellationToken"), new Default()))
            .ToList();
        return new MethodDefinitionNode(
            methodName,
            taskType,
            methodParameters,
            new Block([new Return(new Invoke(
                new Member(new NamedTypeReference("Task"), "FromResult"),
                failure) {
                TypeArguments = [resultType]
            })]));
    }

    private Node ContractTypeNode(string domainTypeName) =>
        ContractValueShape.IsBuiltInClrType(domainTypeName)
            ? ClrTypeNode(ContractValueShape.ClrTypeName(domainTypeName))
            : new NamedTypeReference(domainTypeName);

    private static bool IsContractOwned(ImportedContract surface, string? typeName) {
        if (typeName is null || ContractValueShape.IsBuiltInClrType(typeName))
            return true;
        return surface.Types.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
            || surface.Enums.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
            || surface.EntityKeys.Any(key => string.Equals(key.ReferenceTypeName, typeName, StringComparison.Ordinal));
    }
}
