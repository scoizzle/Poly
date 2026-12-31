using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Validates in-process port declarations: composition-only (non-persistent, <c>uses http</c>),
/// unique names and routes, path placeholders bound to scalar parameters, at most one local value
/// request body, and a local value result type.
/// </summary>
internal sealed class PortAnalyzer : INodeAnalyzer {
    public const string Id = "DomainPortAnalyzer";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [];
    public IReadOnlyList<Type> Produces => [];

    private static readonly HashSet<string> Methods = ["POST", "PUT", "PATCH"];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is Domain domain)
            ValidateDomain(context, domain);
    }

    private static void ValidateDomain(AnalysisContext context, Domain domain) {
        if (domain.Ports.Count == 0)
            return;
        var nonPersistent = !domain.Extensions.Any(id =>
            id is "storage" or "persistence" or "sqlite" or "sqlserver" or "mysql");
        var http = domain.Extensions.Contains("http", StringComparer.Ordinal);
        var declaredNames = domain.Types.Select(type => type.Name)
            .Concat(domain.Views.Select(view => view.Name))
            .Concat(domain.Hubs.Select(hub => hub.Name))
            .Concat(domain.Functions.Select(function => function.Name))
            .Concat(domain.ImportedContracts.Select(contract => contract.Name))
            .ToHashSet(StringComparer.Ordinal);
        var routes = new Dictionary<(string Method, string Path), string>(RouteKeyComparer.Instance);
        foreach (var view in domain.Views) {
            if (!string.IsNullOrEmpty(view.RoutePath))
                routes.TryAdd(("GET", NormalizeRoutePath(view.RoutePath)), $"view '{view.Name}'");
        }
        foreach (var entity in domain.Types.OfType<Entity>()) {
            foreach (var action in entity.Actions.Concat(entity.InitialStage?.Actions ?? [])) {
                if (action.Route is { } route)
                    routes.TryAdd((route.Method.ToUpperInvariant(), NormalizeRoutePath(route.Path)),
                        $"action '{entity.Name}.{action.Name}'");
            }
        }
        foreach (var hub in domain.Hubs) {
            if (!string.IsNullOrEmpty(hub.Path))
                routes.TryAdd(("HUB", NormalizeRoutePath(hub.Path)), $"hub '{hub.Name}'");
        }

        foreach (var port in domain.Ports) {
            if (!declaredNames.Add(port.Name)) {
                Report(context, domain,
                    $"Port name '{port.Name}' duplicates another domain declaration.",
                    DomainModelDiagnosticCodes.PortInvalid);
            }
            if (!nonPersistent) {
                Report(context, domain,
                    $"Port '{port.Name}' is declared in a domain that loads storage or a storage vendor; ports require a non-persistent composition domain.",
                    DomainModelDiagnosticCodes.PortInvalid);
            }
            if (!http) {
                Report(context, domain,
                    $"Port '{port.Name}' is declared without 'uses http'; ports require the HTTP composition domain.",
                    DomainModelDiagnosticCodes.PortInvalid);
            }
            var operationNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var operation in port.Operations) {
                if (!IsIdentifier(operation.Name) || !operationNames.Add(operation.Name)) {
                    Report(context, domain,
                        $"Port '{port.Name}' operation '{operation.Name}' has an invalid or duplicate name.",
                        DomainModelDiagnosticCodes.PortInvalid);
                }
                if (!Methods.Contains(operation.Method, StringComparer.Ordinal)) {
                    Report(context, domain,
                        $"Port '{port.Name}' operation '{operation.Name}' method '{operation.Method}' is not supported; port operations support POST, PUT and PATCH.",
                        DomainModelDiagnosticCodes.PortInvalid);
                }
                ValidateOperation(context, domain, port, operation, routes);
            }
        }
    }

    private static void ValidateOperation(
        AnalysisContext context,
        Domain domain,
        DomainPort port,
        PortOperation operation,
        Dictionary<(string Method, string Path), string> routes) {
        var owner = $"{port.Name}.{operation.Name}";
        if (string.IsNullOrWhiteSpace(operation.Path)
            || !operation.Path.StartsWith('/', StringComparison.Ordinal)
            || operation.Path.Contains('?')
            || operation.Path.Contains('#')
            || operation.Path.Contains("}{", StringComparison.Ordinal)) {
            Report(context, domain,
                $"Port operation '{owner}' route path must start with '/' and contain no query/fragment or adjacent placeholders.",
                DomainModelDiagnosticCodes.PortInvalid);
        }
        var routeKey = (operation.Method.ToUpperInvariant(), NormalizeRoutePath(operation.Path));
        if (routes.TryGetValue(routeKey, out var existing)) {
            Report(context, domain,
                $"Port operation '{owner}' repeats {operation.Method} route '{operation.Path}' already mapped by {existing}.",
                DomainModelDiagnosticCodes.PortInvalid);
        }
        else if (operation.Path.StartsWith('/', StringComparison.Ordinal)) {
            routes[routeKey] = $"port operation '{owner}'";
            foreach (var ((method, path), mapped) in routes.ToList()) {
                if (!string.Equals(path, routeKey.Item2, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (method == "HUB" && routeKey.Item1 != "HUB") {
                    Report(context, domain,
                        $"Port operation '{owner}' path '{operation.Path}' collides with {mapped} hub path.",
                        DomainModelDiagnosticCodes.PortInvalid);
                    break;
                }
            }
        }

        var placeholders = new List<string>();
        var placeholderSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        while (index < operation.Path.Length) {
            var open = operation.Path.IndexOf('{', index);
            if (open < 0)
                break;
            var close = operation.Path.IndexOf('}', open + 1);
            if (close < 0) {
                Report(context, domain,
                    $"Port operation '{owner}' route path '{operation.Path}' has an unclosed placeholder.",
                    DomainModelDiagnosticCodes.PortInvalid);
                break;
            }
            var name = operation.Path[(open + 1)..close];
            if (!IsIdentifier(name) || !placeholderSet.Add(name)) {
                Report(context, domain,
                    $"Port operation '{owner}' route placeholder '{{{name}}}' is invalid or duplicated ignoring case.",
                    DomainModelDiagnosticCodes.PortInvalid);
            }
            placeholders.Add(name);
            index = close + 1;
        }

        var parameters = new Dictionary<string, PortParameter>(StringComparer.Ordinal);
        foreach (var parameter in operation.Parameters) {
            if (!IsIdentifier(parameter.Name) || !parameters.TryAdd(parameter.Name, parameter)) {
                Report(context, domain,
                    $"Port operation '{owner}' parameter '{parameter.Name}' is invalid or duplicated.",
                    DomainModelDiagnosticCodes.PortInvalidParameter);
            }
            if (parameter.Type.Issue is { } issue) {
                Report(context, domain,
                    $"Port operation '{owner}' parameter '{parameter.Name}': {issue.Message}",
                    issue.Code);
            }
        }
        foreach (var parameter in operation.Parameters) {
            var isPath = placeholders.Contains(parameter.Name, StringComparer.Ordinal);
            if (isPath) {
                var type = parameter.Type.TypeName;
                if (!ContractValueShape.IsBuiltInClrType(type) || type == "Binary") {
                    Report(context, domain,
                        $"Port operation '{owner}' path parameter '{parameter.Name}' has unsupported type '{type}'; use a scalar path type.",
                        DomainModelDiagnosticCodes.PortInvalidParameter);
                }
            }
            else if (domain.Types.OfType<ValueType>().FirstOrDefault(type =>
                string.Equals(type.Name, parameter.Type.TypeName, StringComparison.Ordinal)) is not { } bodyType) {
                Report(context, domain,
                    $"Port operation '{owner}' request body parameter '{parameter.Name}' type '{parameter.Type.TypeName}' must be a local value type.",
                    DomainModelDiagnosticCodes.PortUnsupportedType);
            }
            else {
                ValidateRequestBodyType(context, domain, owner, parameter.Name, bodyType);
            }
        }
        foreach (var placeholder in placeholders) {
            if (!parameters.ContainsKey(placeholder)) {
                Report(context, domain,
                    $"Port operation '{owner}' route placeholder '{{{placeholder}}}' binds no parameter of the same name.",
                    DomainModelDiagnosticCodes.PortInvalidParameter);
            }
        }
        var bodyParameters = operation.Parameters.Count(parameter =>
            !placeholders.Contains(parameter.Name, StringComparer.Ordinal));
        if (bodyParameters > 1) {
            Report(context, domain,
                $"Port operation '{owner}' declares {bodyParameters} request body parameters; at most one body parameter is supported.",
                DomainModelDiagnosticCodes.PortUnsupportedType);
        }
        if (!domain.Types.OfType<ValueType>().Any(type =>
            string.Equals(type.Name, operation.ResultType.TypeName, StringComparison.Ordinal))) {
            Report(context, domain,
                $"Port operation '{owner}' result type '{operation.ResultType.TypeName}' must be a local value type.",
                DomainModelDiagnosticCodes.PortUnsupportedType);
        }
        if (operation.ResultType.Issue is { } resultIssue) {
            Report(context, domain,
                $"Port operation '{owner}' result type: {resultIssue.Message}",
                resultIssue.Code);
        }
    }

    private static void ValidateRequestBodyType(
        AnalysisContext context,
        Domain domain,
        string owner,
        string parameterName,
        ValueType bodyType) {
        foreach (var property in bodyType.Properties) {
            if (!ContractValueShape.IsBuiltInClrType(property.Type.TypeName)) {
                Report(context, domain,
                    $"Port operation '{owner}' request value type '{bodyType.Name}' member '{property.Name}' type '{property.Type.TypeName}' is not a built-in scalar; port request validation fails closed on unstructured members.",
                    DomainModelDiagnosticCodes.PortUnsupportedType);
                continue;
            }
            var clrType = ContractValueShape.ClrTypeName(property.Type.TypeName);
            foreach (var constraint in property.Constraints) {
                var supported = constraint switch {
                    RequiredConstraint => true,
                    OptionalConstraint => false,
                    LengthConstraint => clrType == "string",
                    PatternConstraint => clrType == "string",
                    RangeConstraint range => clrType is "long" or "int" or "decimal" or "double" or "float"
                        && range.Intervals is null,
                    _ => false,
                };
                if (!supported) {
                    Report(context, domain,
                        $"Port operation '{owner}' request value type '{bodyType.Name}' member '{property.Name}' uses constraint '{constraint.GetType().Name}', which the modeled port validator cannot check faithfully.",
                        DomainModelDiagnosticCodes.PortUnsupportedConstraint);
                }
            }
        }
    }

    private sealed class RouteKeyComparer : IEqualityComparer<(string Method, string Path)> {
        public static readonly RouteKeyComparer Instance = new();
        public bool Equals((string Method, string Path) x, (string Method, string Path) y) =>
            string.Equals(x.Method, y.Method, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Method, string Path) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Method),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path));
    }

    private static string NormalizeRoutePath(string path) {
        var builder = new System.Text.StringBuilder(path.Length);
        var index = 0;
        while (index < path.Length) {
            var open = path.IndexOf('{', index);
            if (open < 0) {
                builder.Append(path, index, path.Length - index);
                break;
            }
            builder.Append(path, index, open - index);
            var close = path.IndexOf('}', open + 1);
            if (close < 0) {
                builder.Append(path, open, path.Length - open);
                break;
            }
            builder.Append("{}");
            index = close + 1;
        }
        return builder.ToString();
    }

    private static bool IsIdentifier(string? text) {
        if (string.IsNullOrEmpty(text))
            return false;
        if (!char.IsLetter(text[0]) && text[0] != '_')
            return false;
        for (var i = 1; i < text.Length; i++) {
            if (!char.IsLetterOrDigit(text[i]) && text[i] != '_')
                return false;
        }
        return true;
    }

    private static void Report(AnalysisContext context, Domain domain, string message, string code) =>
        context.ReportError(domain, message, code);
}
