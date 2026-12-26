using System.Text;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Extensions.CSharp;

/// <summary>
/// Workspace operation binds (#1576): the VM module carries a placeholder method so the simulator
/// can keep its host-level producer dispatch, while printed workspace C# replaces that method with
/// the injected <c>I&lt;Provider&gt;Operations</c> port call and adds the port property to the consumer.
/// </summary>
internal sealed class OperationBindPrinting {
    internal sealed record Site(
        string MethodName,
        Entity Entity,
        Action Action,
        ContractBinding Binding,
        ImportedContract Contract,
        ContractEndpoint Endpoint,
        string PortProperty);

    private readonly IReadOnlyList<Site> _sites;

    private OperationBindPrinting(IReadOnlyList<Site> sites) => _sites = sites;

    public bool HasBindings => _sites.Count > 0;

    public static OperationBindPrinting Create(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var sites = new List<Site>();
        if (!DomainAccess.WorkspaceDomainApi(domain))
            return new OperationBindPrinting(sites);
        var portNames = WorkspaceOperationPorts.PortNames(domain);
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
            var (entity, action) = target.Value;
            if (!portNames.TryGetValue((entity.Name, contract.Name), out var portName))
                throw new System.Diagnostics.UnreachableException(
                    $"Operation port for {entity.Name}.{contract.Name} was not computed.");
            sites.Add(new Site(
                "__BindOperation_" + binding.Name,
                entity, action, binding, contract, endpoint, portName));
        }
        return new OperationBindPrinting(sites);
    }

    public TypeDefinitionNode Transform(TypeDefinitionNode type) {
        var entitySites = _sites
            .Where(site => string.Equals(site.Entity.Name, type.Name, StringComparison.Ordinal))
            .ToList();
        if (entitySites.Count == 0)
            return type;
        var properties = type.Properties?.ToList() ?? [];
        foreach (var contractName in entitySites.Select(site => site.Contract.Name).Distinct(StringComparer.Ordinal)) {
            var site = entitySites.First(candidate => string.Equals(candidate.Contract.Name, contractName, StringComparison.Ordinal));
            if (properties.Any(p => string.Equals(p.Name, site.PortProperty, StringComparison.Ordinal)))
                continue;
            properties.Add(new PropertyDefinitionNode(
                site.PortProperty,
                new OptionalTypeReference(new NamedTypeReference($"I{contractName}Operations")),
                Getter: new PropertyGetterDefinitionNode(),
                Setter: new PropertySetterDefinitionNode()));
        }
        var methods = type.Methods?.ToList() ?? [];
        for (var index = 0; index < methods.Count; index++) {
            var method = methods[index];
            var site = entitySites.FirstOrDefault(candidate =>
                string.Equals(candidate.MethodName, method.Name, StringComparison.Ordinal));
            if (site is not null)
                methods[index] = method with { Body = BuildBody(site, method) };
        }
        return type with { Properties = properties, Methods = methods };
    }

    private static Block BuildBody(Site site, MethodDefinitionNode method) {
        var self = new ThisReference();
        var operations = new Variable("__operations");
        var result = new Variable("__result");
        var path = $"{site.Entity.Name}.{site.Action.Name}";
        var isVoid = method.ReturnType is NamedTypeReference { TypeArguments: null or { Count: 0 } }
            && string.Equals(((NamedTypeReference)method.ReturnType).FullName, "DomainResult", StringComparison.Ordinal);
        var resultType = method.ReturnType;
        var parameter = site.Action.Parameters.FirstOrDefault(p =>
            string.Equals(p.Name, site.Binding.LocalParameterName, StringComparison.Ordinal)) ?? site.Action.Parameters[0];
        var payload = new Parameter(parameter.Name);

        Node FailureReturn(Node error) =>
            new Return(new Invoke(new Member(resultType, "Failure"), error));
        Node MissingHandler() => new Invoke(
            new Member(new NamedTypeReference("DomainFailure"), "MissingHandler"),
            new Constant($"No {site.Contract.Name} operations are wired for {site.Entity.Name}.{site.Action.Name}."),
            new Constant(path));

        var nodes = new List<Node> {
            new Assignment(operations, new Member(self, site.PortProperty)),
            new IfStatement(
                new Equal(operations, new Constant(null)),
                new Block([FailureReturn(MissingHandler())])),
            new Assignment(result, new Invoke(
                new Member(operations, site.Endpoint.Name), payload)),
            new IfStatement(
                new Poly.AbstractSyntax.Nodes.Not(new Member(result, "Succeeded")),
                new Block([FailureReturn(new Invoke(
                    new Member(new NamedTypeReference("OperationContractResults"), "ToDomainFailure"),
                    result, new Constant(path)))])),
        };
        if (isVoid) {
            nodes.Add(new Return(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"))));
        }
        else {
            nodes.Add(new Return(new Invoke(
                new Member(resultType, "Success"),
                new NullForgiving(new Member(result, "Value")))));
        }
        return new Block(nodes, [operations, result]);
    }

    public string HelperSource(string domainNamespace) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using Poly.Generated.Contracts;");
        sb.AppendLine("using Poly.Runtime;");
        sb.AppendLine();
        sb.AppendLine($"namespace {domainNamespace};");
        sb.AppendLine();
        sb.AppendLine("internal static class OperationContractResults");
        sb.AppendLine("{");
        var hasVoid = _sites.Any(site => site.Endpoint.ResultType is null);
        var hasTyped = _sites.Any(site => site.Endpoint.ResultType is not null);
        if (hasVoid)
            EmitToDomainFailure(sb, "ContractCallResult", generic: false);
        if (hasVoid && hasTyped)
            sb.AppendLine();
        if (hasTyped)
            EmitToDomainFailure(sb, "ContractCallResult<T>", generic: true);
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void EmitToDomainFailure(StringBuilder sb, string parameterType, bool generic) {
        sb.AppendLine($"    public static DomainFailure ToDomainFailure{(generic ? "<T>" : "")}({parameterType} result, string elementPath)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(result);");
        sb.AppendLine("        var message = result.ErrorMessage ?? \"Contract operation failed.\";");
        sb.AppendLine("        var path = result.ElementPath ?? elementPath;");
        sb.AppendLine("        return result.ErrorKind switch");
        sb.AppendLine("        {");
        foreach (var kind in Enum.GetValues<FailureKind>().OrderBy(value => (int)value)) {
            var name = kind.ToString();
            sb.AppendLine($"            ContractErrorKind.{name} => DomainFailure.{name}(message, path, result.Guard),");
        }
        sb.AppendLine("            _ => DomainFailure.Constraint(message, path, result.Guard),");
        sb.AppendLine("        };");
        sb.AppendLine("    }");
    }

    private static (Entity Entity, Action Action)? FindAction(Domain domain, string actionName) {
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
