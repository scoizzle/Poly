using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Validates explicit HTTP routes on composition actions: route shape, path placeholder bindings,
/// request payload and view response, and duplicate routes within the domain. Composition domains
/// have no persistence of their own; analysis and lowering keep real invariants in owning domains.
/// </summary>
internal sealed class ActionRouteAnalyzer : INodeAnalyzer {
    public const string Id = "DomainActionRouteAnalyzer";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(EntityStructureMetadata)];
    public IReadOnlyList<Type> Produces => [];

    private static readonly string[] SupportedMethods = ["GET", "POST", "PUT", "PATCH", "DELETE"];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is Domain domain)
            ValidateDomain(context, domain);
    }

    private static void ValidateDomain(AnalysisContext context, Domain domain) {
        var nonPersistent = !domain.Extensions.Any(id =>
            id is "storage" or "persistence" or "sqlite" or "sqlserver" or "mysql");
        var storage = !nonPersistent;
        var http = domain.Extensions.Contains("http", StringComparer.Ordinal);
        var domainRoutes = new Dictionary<(string Method, string Path), string>(RouteKeyComparer.Instance);
        foreach (var view in domain.Views) {
            if (!string.IsNullOrEmpty(view.RoutePath))
                domainRoutes.TryAdd(("GET", NormalizePath(view.RoutePath)), $"view '{view.Name}'");
        }

        foreach (var entity in domain.Types.OfType<Entity>()) {
            var initialActions = entity.InitialStage?.Actions ?? [];
            foreach (var action in entity.Actions.Concat(initialActions)) {
                if (action.Route is not { } route) {
                    if (action.Result.Members.Count > 0
                        && domain.Views.Any(view => string.Equals(
                            view.Name, action.Result.Members[0].Type.TypeName, StringComparison.Ordinal))) {
                        context.ReportError(action,
                            $"Action '{entity.Name}.{action.Name}' returns view '{action.Result.Members[0].Type.TypeName}' without declaring a route; a composition view response requires a routed action.",
                            DomainModelDiagnosticCodes.ActionRouteUnsupportedShape);
                    }
                    continue;
                }
                ValidateRoute(context, domain, entity, action, route, storage, http, domainRoutes);
            }
            foreach (var stage in entity.Stages) {
                if (ReferenceEquals(stage, entity.InitialStage))
                    continue;
                foreach (var action in stage.Actions) {
                    if (action.Route is null)
                        continue;
                    context.ReportError(action,
                        $"Action '{entity.Name}.{action.Name}' declares a route on stage '{stage.Name}'; composition action routes are supported only on entity-level or initial-stage actions.",
                        DomainModelDiagnosticCodes.ActionRouteUnsupportedShape);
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

    private static void ValidateRoute(
        AnalysisContext context,
        Domain domain,
        Entity entity,
        Action action,
        ActionRoute route,
        bool storage,
        bool http,
        Dictionary<(string Method, string Path), string> domainRoutes) {
        var owner = $"{entity.Name}.{action.Name}";
        if (storage) {
            context.ReportError(
                action,
                $"Action '{owner}' declares a route in a domain that loads storage or a storage vendor; composition action routes require a non-persistent domain.",
                DomainModelDiagnosticCodes.ActionRouteStorageUnsupported);
        }
        else if (!http) {
            context.ReportError(
                action,
                $"Action '{owner}' declares a route in a domain without 'uses http'; add 'uses http' so the route is emitted by the composition host and contract.",
                DomainModelDiagnosticCodes.ActionRouteHttpRequired);
        }
        if (!SupportedMethods.Contains(route.Method, StringComparer.Ordinal)) {
            context.ReportError(
                action,
                $"Action '{owner}' route method '{route.Method}' is not supported; supported methods are GET, POST, PUT, PATCH and DELETE.",
                DomainModelDiagnosticCodes.ActionRouteInvalidRoute);
        }

        var bindings = new Dictionary<string, (string TypeName, bool IsCreate, string Name)>(StringComparer.Ordinal);
        var nameByCase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void AddBinding(string name, string typeName, bool isCreate) {
            if (!nameByCase.TryAdd(name, name)) {
                context.ReportError(
                    action,
                    $"Action '{owner}' route binding '{name}' collides case-insensitively with '{nameByCase[name]}'.",
                    DomainModelDiagnosticCodes.ActionRouteInvalidRoute);
                return;
            }
            bindings[name] = (typeName, isCreate, name);
        }
        if (context.GetStructure(entity) is { } structure) {
            foreach (var slot in structure.CreateSlots) {
                if (slot.Kind != CreateSlotKind.Required || slot.Default is not null)
                    continue;
                var typeName = slot.Type.TypeName;
                AddBinding(slot.Name, typeName, isCreate: true);
            }
        }
        foreach (var parameter in action.Parameters)
            AddBinding(parameter.Name, parameter.Type.TypeName, isCreate: false);

        var path = route.Path;
        if (string.IsNullOrEmpty(path) || path[0] != '/') {
            context.ReportError(
                action,
                $"Action '{owner}' route path must start with '/'.",
                DomainModelDiagnosticCodes.ActionRouteInvalidRoute);
            return;
        }
        var placeholders = new HashSet<string>(StringComparer.Ordinal);
        var placeholderByCase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        var malformed = false;
        while (i < path.Length) {
            var ch = path[i];
            if (ch == '{') {
                if (i > 0 && path[i - 1] == '}') {
                    context.ReportError(action, $"Action '{owner}' route path has adjacent placeholders with no literal between them.",
                        DomainModelDiagnosticCodes.ActionRouteInvalidRoute);
                    malformed = true;
                    break;
                }
                var close = path.IndexOf('}', i + 1);
                if (close < 0) {
                    context.ReportError(action, $"Action '{owner}' route path has an unclosed placeholder.",
                        DomainModelDiagnosticCodes.ActionRouteInvalidRoute);
                    malformed = true;
                    break;
                }
                var name = path[(i + 1)..close];
                if (!IsIdentifier(name)) {
                    context.ReportError(action, $"Action '{owner}' route path has an invalid placeholder '{{{name}}}'.",
                        DomainModelDiagnosticCodes.ActionRouteInvalidRoute);
                    malformed = true;
                    break;
                }
                if (!placeholderByCase.TryAdd(name, name)) {
                    context.ReportError(action, $"Action '{owner}' route path repeats placeholder '{{{name}}}' (route names are case-insensitive).",
                        DomainModelDiagnosticCodes.ActionRouteInvalidRoute);
                    malformed = true;
                }
                placeholders.Add(name);
                i = close + 1;
                continue;
            }
            if (ch == '}') {
                context.ReportError(action, $"Action '{owner}' route path has an unmatched '}}'.",
                    DomainModelDiagnosticCodes.ActionRouteInvalidRoute);
                malformed = true;
                break;
            }
            i++;
        }
        if (!malformed) {
            foreach (var placeholder in placeholders) {
                if (bindings.TryGetValue(placeholder, out var bound)) {
                    if (!IsRouteScalar(domain, bound.TypeName)) {
                        context.ReportError(action,
                            $"Action '{owner}' route placeholder '{{{placeholder}}}' binds non-scalar type '{bound.TypeName}'; path parameters must be scalar.",
                            DomainModelDiagnosticCodes.ActionRouteInvalidRoute);
                    }
                    continue;
                }
                var match = bindings.Keys.FirstOrDefault(name =>
                    string.Equals(name, placeholder, StringComparison.OrdinalIgnoreCase));
                if (match is not null) {
                    context.ReportError(action,
                        $"Action '{owner}' route placeholder '{{{placeholder}}}' conflicts case-insensitively with binding '{match}'.",
                        DomainModelDiagnosticCodes.ActionRouteInvalidRoute);
                }
                else {
                    context.ReportError(action,
                        $"Action '{owner}' route placeholder '{{{placeholder}}}' names no action parameter or required composition entity key.",
                        DomainModelDiagnosticCodes.ActionRouteInvalidRoute);
                }
            }
        }

        var pathBound = placeholders;
        foreach (var parameter in action.Parameters) {
            if (pathBound.Contains(parameter.Name))
                continue;
            if (pathBound.Any(p => string.Equals(p, parameter.Name, StringComparison.OrdinalIgnoreCase))) {
                // Already reported above.
                continue;
            }
            if (!IsRequestPayload(domain, parameter.Type.TypeName)) {
                context.ReportError(action,
                    $"Action '{owner}' request parameter '{parameter.Name}' has type '{parameter.Type.TypeName}', which is not a value payload or scalar accepted as a JSON request body.",
                    DomainModelDiagnosticCodes.ActionRouteRequestUnsupported);
            }
        }
        foreach (var slot in (context.GetStructure(entity)?.CreateSlots ?? []).Where(slot =>
            slot.Kind == CreateSlotKind.Required && slot.Default is null)) {
            if (pathBound.Contains(slot.Name))
                continue;
            if (HasBinding(pathBound, slot.Name))
                continue;
            context.ReportError(action,
                $"Action '{owner}' required composition key '{slot.Name}' does not appear in route path '{route.Path}'.",
                DomainModelDiagnosticCodes.ActionRouteInvalidRoute);
        }

        var bodyParameters = action.Parameters.Where(parameter =>
            !pathBound.Contains(parameter.Name)
            && !pathBound.Any(p => string.Equals(p, parameter.Name, StringComparison.OrdinalIgnoreCase))).ToList();
        if (bodyParameters.Count > 1) {
            context.ReportError(action,
                $"Action '{owner}' declares {bodyParameters.Count} request body parameters ({string.Join(", ", bodyParameters.Select(p => p.Name))}); exactly one JSON body value is supported.",
                DomainModelDiagnosticCodes.ActionRouteRequestUnsupported);
        }
        if (bodyParameters.Count > 0 && route.Method is "GET" or "DELETE") {
            context.ReportError(action,
                $"Action '{owner}' route method '{route.Method}' cannot carry a JSON request body.",
                DomainModelDiagnosticCodes.ActionRouteRequestUnsupported);
        }

        DomainView? resultView = null;
        if (action.Result.Members.Count > 0) {
            var resultType = action.Result.Members[0].Type.TypeName;
            var view = domain.Views.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, resultType, StringComparison.Ordinal));
            if (view is null) {
                context.ReportError(action,
                    $"Action '{owner}' returns '{resultType}', which is not a view declared in domain '{domain.Name}'.",
                    DomainModelDiagnosticCodes.ActionRouteUnsupportedShape);
            }
            else {
                resultView = view;
                ValidateViewResponse(context, domain, entity, action, owner, view, bindings, placeholders);
            }
        }

        var knownFailureCodes = ActionFailureCodeFacts.Collect(domain, entity, action, resultView);
        var operationAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        if (resultView is { NotFoundNull: true } notFoundView) {
            var viewNotFoundCode = FailureCodes.ViewNotFound(domain.Name, notFoundView.Name);
            var viewAlias = notFoundView.NotFoundNullAlias;
            if (notFoundView.Failures is not null) {
                foreach (var entry in notFoundView.Failures) {
                    if (string.Equals(entry.Code, viewNotFoundCode, StringComparison.Ordinal))
                        viewAlias = entry.Alias ?? viewAlias;
                }
            }
            if (viewAlias is { } alias)
                operationAliases[alias] = viewNotFoundCode;
        }
        FailureContractValidation.Validate(
            context, action, route.Failures, $"Action '{owner}'", DomainModelDiagnosticCodes.ActionRouteInvalidFailure,
            isKnownCode: code => FailureContractValidation.IsKindCode(code) || knownFailureCodes.Contains(code),
            operationAliases: operationAliases);

        var key = (route.Method, NormalizePath(route.Path));
        if (domainRoutes.TryGetValue(key, out var existing)) {
            context.ReportError(action,
                $"Action '{owner}' route {route.Method} '{route.Path}' is already mapped by {existing} in domain '{domain.Name}'.",
                DomainModelDiagnosticCodes.ActionRouteInvalidRoute);
        }
        else {
            domainRoutes[key] = $"action '{owner}'";
        }
    }

    private static bool HasBinding(HashSet<string> pathBound, string name) =>
        pathBound.Any(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));

    private static string NormalizePath(string path) {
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

    private static void ValidateViewResponse(
        AnalysisContext context,
        Domain domain,
        Entity entity,
        Action action,
        string owner,
        DomainView view,
        Dictionary<string, (string TypeName, bool IsCreate, string Name)> bindings,
        HashSet<string> placeholders) {
        foreach (var parameter in view.Parameters) {
            var match = placeholders.FirstOrDefault(p =>
                string.Equals(p, parameter.Name, StringComparison.OrdinalIgnoreCase));
            if (match is null || !bindings.TryGetValue(match, out var binding)) {
                context.ReportError(action,
                    $"Action '{owner}' returns view '{view.Name}', whose parameter '{parameter.Name}' is not bound by the action route path.",
                    DomainModelDiagnosticCodes.ActionRouteViewMismatch);
                continue;
            }
            if (!TypesMatch(binding.TypeName, parameter.Type.TypeName)) {
                context.ReportError(action,
                    $"Action '{owner}' route binding '{match}' has type '{binding.TypeName}', which does not match view '{view.Name}' parameter '{parameter.Name}' type '{parameter.Type.TypeName}'.",
                    DomainModelDiagnosticCodes.ActionRouteViewMismatch);
            }
        }
    }

    private static bool IsRouteScalar(Domain domain, string typeName) =>
        ContractValueShape.IsBuiltInClrType(typeName)
        || domain.Types.OfType<EnumType>().Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || domain.ImportedContracts.Any(contract =>
            contract.Enums.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal)));

    private static bool IsRequestPayload(Domain domain, string typeName) =>
        ContractValueShape.IsBuiltInClrType(typeName)
        || domain.Types.OfType<Poly.DomainModeling.Ontology.ValueType>().Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || domain.ImportedContracts.Any(contract =>
            contract.Types.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
            || contract.Enums.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal)))
        || domain.Types.OfType<EnumType>().Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || domain.Types.OfType<NamedConstrainedType>().Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal));

    private static bool TypesMatch(string left, string right) =>
        string.Equals(left, right, StringComparison.Ordinal)
        || string.Equals(
            ContractValueShape.ClrTypeName(left),
            ContractValueShape.ClrTypeName(right),
            StringComparison.Ordinal);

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
}
