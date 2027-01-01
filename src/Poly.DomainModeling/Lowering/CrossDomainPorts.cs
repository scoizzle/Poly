using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using AccessModifier = Poly.Introspection.AccessModifier;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// The one naming and declaration source for direct cross-domain access ports: the module
/// interfaces a caller action receives, the port parameter names threaded through callers, and
/// the sync (plus future async) method names for imported actions, fields, and policies.
/// </summary>
public static class CrossDomainPorts {
    /// <summary>
    /// The generated C# interface name for one imported entity surface: <c>I&lt;Entity&gt;Access</c>
    /// when the entity name starts with the contract owner name and continues with an uppercase
    /// letter (for example <c>Parity</c> + <c>ParityReport</c> → <c>IParityReportAccess</c>), else
    /// <c>I&lt;Owner&gt;&lt;Entity&gt;Access</c> (for example <c>Billing</c> + <c>Entitlement</c> →
    /// <c>IBillingEntitlementAccess</c>).
    /// </summary>
    public static string InterfaceName(ImportedContract contract, ContractEntitySurface surface) {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(surface);
        var owner = DomainTypeMapping.ToPascalCase(contract.Name);
        var entity = DomainTypeMapping.ToPascalCase(surface.Entity);
        var stem = entity.Length > owner.Length
            && entity.StartsWith(owner, StringComparison.Ordinal)
            && char.IsUpper(entity[owner.Length])
                ? entity
                : owner + entity;
        return $"I{stem}Access";
    }

    /// <summary>
    /// The camelCase port parameter name derived from the interface name (<c>IParityReportAccess</c>
    /// → <c>parityReportAccess</c>, <c>IBillingEntitlementAccess</c> → <c>billingEntitlementAccess</c>),
    /// suffixed <c>Port</c>, <c>Port2</c>, … while it collides with a reserved name (authored action
    /// parameters and <c>db</c>).
    /// </summary>
    public static string ParameterName(
        ImportedContract contract, ContractEntitySurface surface, IEnumerable<string> reserved) {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(reserved);
        var interfaceName = InterfaceName(contract, surface);
        var baseName = DomainTypeMapping.ToCamelCase(interfaceName[1..]);
        var taken = new HashSet<string>(reserved, StringComparer.Ordinal);
        if (!taken.Contains(baseName))
            return baseName;
        var candidate = baseName + "Port";
        var suffix = 2;
        while (taken.Contains(candidate))
            candidate = baseName + "Port" + suffix++;
        return candidate;
    }

    /// <summary>The Async-suffixed name of a generated async module method.</summary>
    public static string AsyncName(string methodName) {
        ArgumentException.ThrowIfNullOrEmpty(methodName);
        return methodName.EndsWith("Async", StringComparison.Ordinal) ? methodName : methodName + "Async";
    }

    public static string ActionMethodName(string actionName) {
        ArgumentException.ThrowIfNullOrEmpty(actionName);
        return actionName;
    }

    public static string ActionAsyncMethodName(string actionName) =>
        ActionMethodName(actionName) + "Async";

    public static string FieldMethodName(string fieldName) {
        ArgumentException.ThrowIfNullOrEmpty(fieldName);
        return "Read" + DomainTypeMapping.ToPascalCase(fieldName);
    }

    public static string FieldAsyncMethodName(string fieldName) =>
        FieldMethodName(fieldName) + "Async";

    public static string PolicyMethodName(string policyName) {
        ArgumentException.ThrowIfNullOrEmpty(policyName);
        return "Check" + DomainTypeMapping.ToPascalCase(policyName);
    }

    public static string PolicyAsyncMethodName(string policyName) =>
        PolicyMethodName(policyName) + "Async";

    /// <summary>The one missing-target ElementPath shared by the simulator and generated access adapters.</summary>
    public static string MissingTargetPath(ContractEntityKey key) {
        ArgumentNullException.ThrowIfNull(key);
        var field = key.KeyFields.FirstOrDefault();
        return field is null
            ? key.Entity
            : $"{key.Entity}.{DomainTypeMapping.ToCamelCase(field.Name)}";
    }

    /// <summary>
    /// The ordered parameter list of an imported action operation: declared key fields first
    /// (contract names as-is), then the action's parameters in declaration order. An action
    /// parameter whose name collides with a key field is suffixed <c>Value</c> (repeated while it
    /// still collides) so every parameter is unique and deterministic.
    /// </summary>
    public static IReadOnlyList<(string Name, string TypeName)> MethodParameters(
        ContractEntityKey key, IReadOnlyList<ContractActionParameter> actionParameters) {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(actionParameters);
        var parameters = new List<(string Name, string TypeName)>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in key.KeyFields) {
            parameters.Add((field.Name, field.TypeName));
            taken.Add(field.Name);
        }
        foreach (var parameter in actionParameters) {
            var name = parameter.Name;
            if (!taken.Add(name)) {
                var candidate = name + "Value";
                while (!taken.Add(candidate))
                    candidate += "Value";
                name = candidate;
            }
            parameters.Add((name, parameter.TypeName));
        }
        return parameters;
    }

    /// <summary>The module declaration for one imported entity surface's access interface.</summary>
    internal static TypeDefinitionNode BuildInterface(
        ImportedContract contract,
        ContractEntitySurface surface,
        Domain domain,
        INodeMetadataProvider metadata) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(metadata);
        var key = contract.EntityKeys.FirstOrDefault(candidate =>
            string.Equals(candidate.Entity, surface.Entity, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"Imported entity '{surface.Entity}' on contract '{contract.Name}' exports a direct-call surface but has no key(...) schema.");
        var methods = new List<MethodDefinitionNode>();
        foreach (var action in surface.Actions) {
            var parameters = MethodParameters(key, action.Parameters)
                .Select(parameter => new Parameter(parameter.Name, MapType(parameter.TypeName, domain, metadata)))
                .ToList();
            if (action.UsesActor)
                parameters.Add(new Parameter(ActorRuntimeNames.PrincipalParameter,
                    new OptionalTypeReference(new NamedTypeReference("Principal", "Poly.Runtime")),
                    new Constant(null!)));
            Node returnType = action.ResultType is { } resultType
                ? ResultOfType(MapType(resultType, domain, metadata))
                : new NamedTypeReference("DomainResult");
            methods.Add(new MethodDefinitionNode(
                ActionMethodName(action.Name),
                returnType,
                Parameters: parameters,
                Body: null,
                AccessModifier: AccessModifier.Public));
        }
        foreach (var field in surface.Fields) {
            var parameters = KeyParameters(key, domain, metadata);
            var fieldType = MapType(field.TypeName, domain, metadata);
            if (field.IsOptional)
                fieldType = new OptionalTypeReference(fieldType);
            var returnType = ResultOfType(fieldType);
            methods.Add(new MethodDefinitionNode(
                FieldMethodName(field.Name),
                returnType,
                Parameters: parameters,
                Body: null,
                AccessModifier: AccessModifier.Public));
        }
        foreach (var policy in surface.Policies) {
            var parameters = KeyParameters(key, domain, metadata);
            methods.Add(new MethodDefinitionNode(
                PolicyMethodName(policy),
                DomainModuleLowering.BoolResultType(),
                Parameters: parameters,
                Body: null,
                AccessModifier: AccessModifier.Public));
        }
        return new TypeDefinitionNode(
            InterfaceName(contract, surface),
            Form: TypeDeclarationForm.Interface,
            Methods: methods.Count > 0 ? methods : null,
            AccessModifier: AccessModifier.Public);
    }

    private static List<Parameter> KeyParameters(
        ContractEntityKey key, Domain domain, INodeMetadataProvider metadata) =>
        [.. MethodParameters(key, []).Select(parameter =>
            new Parameter(parameter.Name, MapType(parameter.TypeName, domain, metadata)))];

    private static Node MapType(string typeName, Domain domain, INodeMetadataProvider metadata) =>
        DomainModuleLowering.MapDomainTypeRef(new DomainTypeReference(typeName), domain, metadata);

    private static Node ResultOfType(Node valueType) =>
        new NamedTypeReference("DomainResult", TypeArguments: [valueType]);

    /// <summary>Existing deterministic unique-parameter rule shared with event handler names.</summary>
    internal static string UniqueParameterName(string baseName, IReadOnlySet<string> reserved, string suffix) {
        var name = baseName;
        while (reserved.Contains(name) || name is "db")
            name += suffix;
        return name;
    }
}
