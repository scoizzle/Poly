using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Validates named read-only <see cref="DomainView"/> declarations: unique names and members,
/// route placeholder/parameter agreement, imported single-column key sources with key-typed
/// parameters, direct exported source fields, and non-blank not-found codes. Every finding is
/// an error; slice 2 views are GET-only (the parser rejects other methods) and have no
/// persistence or lowering of their own yet.
/// </summary>
internal sealed class ViewAnalyzer : INodeAnalyzer {
    public const string Id = "DomainViewAnalyzer";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [];
    public IReadOnlyList<Type> Produces => [];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is Domain domain)
            ValidateDomain(context, domain);
    }

    private static readonly HashSet<string> RecordSynthesizedMembers = new(StringComparer.Ordinal) {
        "ToString", "GetHashCode", "Equals", "Deconstruct", "EqualityContract",
    };

    private static void ValidateDomain(AnalysisContext context, Domain domain) {
        var domainNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in domain.Types)
            domainNames.Add(type.Name);
        foreach (var function in domain.Functions)
            domainNames.Add(function.Name);
        foreach (var contract in domain.ImportedContracts) {
            domainNames.Add(contract.Name);
            foreach (var enumType in contract.Enums)
                domainNames.Add(enumType.Name);
            foreach (var valueType in contract.Types)
                domainNames.Add(valueType.Name);
            foreach (var namedType in contract.NamedTypes)
                domainNames.Add(namedType.Name);
            foreach (var entity in contract.Entities)
                domainNames.Add(entity);
            foreach (var surface in contract.EntitySurfaces)
                domainNames.Add(surface.Entity);
            foreach (var key in contract.EntityKeys) {
                domainNames.Add(key.Entity);
                domainNames.Add(key.ReferenceTypeName);
            }
        }

        var viewNames = new HashSet<string>(domainNames, StringComparer.Ordinal);
        var routes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var view in domain.Views) {
            if (!viewNames.Add(view.Name)) {
                context.ReportError(
                    domain,
                    $"View name '{view.Name}' duplicates another view or a domain declaration.",
                    DomainModelDiagnosticCodes.ViewDuplicateName);
            }
            if (!string.IsNullOrEmpty(view.RoutePath)) {
                var normalized = NormalizeRoutePath(view.RoutePath);
                if (routes.TryGetValue(normalized, out var existingView)) {
                    context.ReportError(
                        domain,
                        $"View '{view.Name}' repeats GET route '{view.RoutePath}' already mapped by view '{existingView}'.",
                        DomainModelDiagnosticCodes.ViewInvalidRoute);
                }
                else {
                    routes[normalized] = view.Name;
                }
            }
            ValidateView(context, domain, view);
        }
    }

    private static void ValidateView(AnalysisContext context, Domain domain, DomainView view) {
        var parameters = new Dictionary<string, ViewParameter>(StringComparer.Ordinal);
        foreach (var parameter in view.Parameters) {
            if (string.IsNullOrWhiteSpace(parameter.Name) || !IsIdentifier(parameter.Name)) {
                Report(context, domain,
                    $"View '{view.Name}' has an invalid parameter name '{parameter.Name}'.",
                    DomainModelDiagnosticCodes.ViewDuplicateMember);
                continue;
            }
            if (!parameters.TryAdd(parameter.Name, parameter))
                Report(context, domain,
                    $"View '{view.Name}' declares parameter '{parameter.Name}' more than once.",
                    DomainModelDiagnosticCodes.ViewDuplicateParameter);
            if (parameter.Type.Issue is { } issue)
                Report(context, domain,
                    $"View '{view.Name}' parameter '{parameter.Name}': {issue.Message}",
                    issue.Code);
        }

        var sourceNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in view.Sources) {
            if (string.IsNullOrWhiteSpace(source.Name) || !IsIdentifier(source.Name)) {
                Report(context, domain,
                    $"View '{view.Name}' has an invalid source name '{source.Name}'.",
                    DomainModelDiagnosticCodes.ViewDuplicateMember);
            }
            else if (!sourceNames.Add(source.Name))
                Report(context, domain,
                    $"View '{view.Name}' declares source '{source.Name}' more than once.",
                    DomainModelDiagnosticCodes.ViewDuplicateMember);
            else if (parameters.ContainsKey(source.Name))
                Report(context, domain,
                    $"View '{view.Name}' source '{source.Name}' collides with a parameter of the same name.",
                    DomainModelDiagnosticCodes.ViewDuplicateMember);
        }

        var fieldNames = new HashSet<string>(StringComparer.Ordinal);
        var fieldPropertyNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in view.Fields) {
            if (string.IsNullOrWhiteSpace(field.Name) || !IsIdentifier(field.Name)) {
                Report(context, domain,
                    $"View '{view.Name}' has an invalid field name '{field.Name}'.",
                    DomainModelDiagnosticCodes.ViewDuplicateMember);
                continue;
            }
            if (!fieldNames.Add(field.Name))
                Report(context, domain,
                    $"View '{view.Name}' declares field '{field.Name}' more than once.",
                    DomainModelDiagnosticCodes.ViewDuplicateMember);
            else if (parameters.ContainsKey(field.Name))
                Report(context, domain,
                    $"View '{view.Name}' field '{field.Name}' collides with a parameter of the same name.",
                    DomainModelDiagnosticCodes.ViewDuplicateMember);
            else if (sourceNames.Contains(field.Name))
                Report(context, domain,
                    $"View '{view.Name}' field '{field.Name}' collides with a source of the same name.",
                    DomainModelDiagnosticCodes.ViewDuplicateMember);
            else if (!fieldPropertyNames.Add(DomainTypeMapping.ToPascalCase(field.Name)))
                Report(context, domain,
                    $"View '{view.Name}' field '{field.Name}' generates property '{DomainTypeMapping.ToPascalCase(field.Name)}', which collides with another field's generated property.",
                    DomainModelDiagnosticCodes.ViewDuplicateMember);
            var propertyName = DomainTypeMapping.ToPascalCase(field.Name);
            if (string.Equals(propertyName, view.Name, StringComparison.Ordinal))
                Report(context, domain,
                    $"View '{view.Name}' field '{field.Name}' generates property '{propertyName}', which matches the enclosing record name.",
                    DomainModelDiagnosticCodes.ViewDuplicateMember);
            else if (RecordSynthesizedMembers.Contains(propertyName))
                Report(context, domain,
                    $"View '{view.Name}' field '{field.Name}' generates property '{propertyName}', which collides with a record-synthesized member.",
                    DomainModelDiagnosticCodes.ViewDuplicateMember);
        }

        ValidateRoute(context, domain, view, parameters);
        ValidateSources(context, domain, view, parameters);
        ValidateFields(context, domain, view, sourceNames);

        if (view.NotFoundNullAlias is { } alias && string.IsNullOrWhiteSpace(alias))
            Report(context, domain,
                $"View '{view.Name}' notFoundNull alias must not be blank.",
                DomainModelDiagnosticCodes.ViewInvalidNotFoundNull);
        var canonicalNotFound = FailureCodes.ViewNotFound(domain.Name, view.Name);
        var operationAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        if (view.NotFoundNull && view.NotFoundNullAlias is { } notFoundAlias && !string.IsNullOrWhiteSpace(notFoundAlias))
            operationAliases[notFoundAlias] = canonicalNotFound;
        FailureContractValidation.Validate(
            context, domain, view.Failures, $"View '{view.Name}'", DomainModelDiagnosticCodes.ViewInvalidFailure,
            isKnownCode: code => string.Equals(code, canonicalNotFound, StringComparison.Ordinal),
            unknownCodeMessage: $"View '{view.Name}' can only map its canonical not-found code '{canonicalNotFound}'.",
            operationAliases: operationAliases);
        if (view.Failures is { Count: > 0 }) {
            if (!view.NotFoundNull) {
                Report(context, domain,
                    $"View '{view.Name}' declares failure mappings but no notFoundNull declaration; add 'notFoundNull' so the mapped code can fire.",
                    DomainModelDiagnosticCodes.ViewInvalidFailure);
            }
            foreach (var entry in view.Failures) {
                if (entry.Status is { } status && status != 404) {
                    Report(context, domain,
                        $"View '{view.Name}' not-found failure '{entry.Code}' must keep status 404 because the contract treats it as null-on-404; got {status}.",
                        DomainModelDiagnosticCodes.ViewInvalidFailure);
                }
                if (string.Equals(entry.Code, canonicalNotFound, StringComparison.Ordinal)
                    && entry.Alias is { } mappingAlias
                    && view.NotFoundNullAlias is { } declaredAlias
                    && !string.Equals(mappingAlias, declaredAlias, StringComparison.Ordinal)) {
                    Report(context, domain,
                        $"View '{view.Name}' declares two aliases for not-found code '{canonicalNotFound}': '{declaredAlias}' and '{mappingAlias}'.",
                        DomainModelDiagnosticCodes.ViewInvalidFailure);
                }
            }
        }
    }

    private static void ValidateRoute(
        AnalysisContext context,
        Domain domain,
        DomainView view,
        IReadOnlyDictionary<string, ViewParameter> parameters) {
        var path = view.RoutePath;
        if (string.IsNullOrEmpty(path) || path[0] != '/') {
            Report(context, domain,
                $"View '{view.Name}' route path must start with '/'.",
                DomainModelDiagnosticCodes.ViewInvalidRoute);
            return;
        }

        var parametersByCase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in parameters.Keys) {
            if (!parametersByCase.TryAdd(parameter, parameter))
                Report(context, domain,
                    $"View '{view.Name}' parameters '{parametersByCase[parameter]}' and '{parameter}' conflict case-insensitively in the route.",
                    DomainModelDiagnosticCodes.ViewInvalidRoute);
        }

        var placeholders = new HashSet<string>(StringComparer.Ordinal);
        var placeholdersByCase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        while (i < path.Length) {
            var ch = path[i];
            if (ch == '{') {
                if (i > 0 && path[i - 1] == '}')
                    Report(context, domain,
                        $"View '{view.Name}' route path has adjacent placeholders with no literal between them.",
                        DomainModelDiagnosticCodes.ViewInvalidRoute);
                var close = path.IndexOf('}', i + 1);
                if (close < 0) {
                    Report(context, domain,
                        $"View '{view.Name}' route path has an unclosed placeholder.",
                        DomainModelDiagnosticCodes.ViewInvalidRoute);
                    return;
                }
                var name = path[(i + 1)..close];
                if (!IsIdentifier(name)) {
                    Report(context, domain,
                        $"View '{view.Name}' route path has an invalid placeholder '{{{name}}}'.",
                        DomainModelDiagnosticCodes.ViewInvalidRoute);
                    return;
                }
                if (!placeholdersByCase.TryAdd(name, name))
                    Report(context, domain,
                        $"View '{view.Name}' route path repeats placeholder '{{{name}}}' (route names are case-insensitive).",
                        DomainModelDiagnosticCodes.ViewInvalidRoute);
                placeholders.Add(name);
                i = close + 1;
                continue;
            }
            if (ch == '}') {
                Report(context, domain,
                    $"View '{view.Name}' route path has an unmatched '}}'.",
                    DomainModelDiagnosticCodes.ViewInvalidRoute);
                return;
            }
            i++;
        }

        foreach (var placeholder in placeholders) {
            if (!parameters.ContainsKey(placeholder)) {
                if (parametersByCase.TryGetValue(placeholder, out var parameter))
                    Report(context, domain,
                        $"View '{view.Name}' route placeholder '{{{placeholder}}}' conflicts case-insensitively with parameter '{parameter}'.",
                        DomainModelDiagnosticCodes.ViewInvalidRoute);
                else
                    Report(context, domain,
                        $"View '{view.Name}' route placeholder '{{{placeholder}}}' names no declared parameter.",
                        DomainModelDiagnosticCodes.ViewInvalidRoute);
            }
        }
        foreach (var parameter in parameters.Keys) {
            if (!placeholders.Contains(parameter))
                Report(context, domain,
                    $"View '{view.Name}' parameter '{parameter}' does not appear in the route path.",
                    DomainModelDiagnosticCodes.ViewInvalidRoute);
        }
    }

    private static void ValidateSources(
        AnalysisContext context,
        Domain domain,
        DomainView view,
        IReadOnlyDictionary<string, ViewParameter> parameters) {
        foreach (var source in view.Sources) {
            var entityKey = domain.ImportedContracts
                .SelectMany(contract => contract.EntityKeys)
                .FirstOrDefault(key => string.Equals(key.Entity, source.Entity, StringComparison.Ordinal));
            if (entityKey is null) {
                Report(context, domain,
                    $"View '{view.Name}' source '{source.Name}' names '{source.Entity}', which is not an imported public keyed entity.",
                    DomainModelDiagnosticCodes.ViewUnknownSource);
                continue;
            }
            if (entityKey.KeyFields.Count != 1) {
                Report(context, domain,
                    $"View '{view.Name}' source '{source.Name}' targets '{source.Entity}' with " +
                    $"{(entityKey.KeyFields.Count == 0 ? "no key" : "a composite key")}; slice 2 views require a single-column key.",
                    DomainModelDiagnosticCodes.ViewCompositeKey);
                continue;
            }
            var keyField = entityKey.KeyFields[0];
            if (!string.Equals(keyField.Name, source.KeyField, StringComparison.Ordinal)) {
                Report(context, domain,
                    $"View '{view.Name}' source '{source.Name}' key field '{source.KeyField}' is not '{source.Entity}' key '{keyField.Name}'.",
                    DomainModelDiagnosticCodes.ViewInvalidKeyField);
                continue;
            }
            if (!parameters.TryGetValue(source.ParameterName, out var parameter)) {
                Report(context, domain,
                    $"View '{view.Name}' source '{source.Name}' names undeclared parameter '{source.ParameterName}'.",
                    DomainModelDiagnosticCodes.ViewUnknownParameter);
                continue;
            }
            if (!TypesMatch(parameter.Type.TypeName, keyField.TypeName)) {
                Report(context, domain,
                    $"View '{view.Name}' source '{source.Name}' parameter '{source.ParameterName}' has type " +
                    $"'{parameter.Type.TypeName}', which does not match key field '{source.Entity}.{keyField.Name}' type '{keyField.TypeName}'.",
                    DomainModelDiagnosticCodes.ViewKeyTypeMismatch);
            }
        }
    }

    private static bool TypesMatch(string parameterType, string keyType) =>
        string.Equals(parameterType, keyType, StringComparison.Ordinal)
        || string.Equals(
            ContractValueShape.ClrTypeName(parameterType),
            ContractValueShape.ClrTypeName(keyType),
            StringComparison.Ordinal);

    private static void ValidateFields(
        AnalysisContext context,
        Domain domain,
        DomainView view,
        IReadOnlySet<string> sourceNames) {
        var sources = view.Sources
            .GroupBy(source => source.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        foreach (var field in view.Fields) {
            if (!sourceNames.Contains(field.SourceName) || !sources.TryGetValue(field.SourceName, out var source)) {
                Report(context, domain,
                    $"View '{view.Name}' field '{field.Name}' references undeclared source '{field.SourceName}'.",
                    DomainModelDiagnosticCodes.ViewUnknownField);
                continue;
            }
            if (!IsIdentifier(field.FieldName)) {
                Report(context, domain,
                    $"View '{view.Name}' field '{field.Name}' has invalid member access '{field.FieldName}'; only direct source member reads are supported.",
                    DomainModelDiagnosticCodes.ViewUnknownField);
                continue;
            }

            var surface = domain.ImportedContracts
                .SelectMany(contract => contract.EntitySurfaces)
                .FirstOrDefault(candidate => string.Equals(candidate.Entity, source.Entity, StringComparison.Ordinal));
            var isField = surface?.Fields.Any(candidate =>
                string.Equals(candidate.Name, field.FieldName, StringComparison.Ordinal)) == true;
            var isKey = domain.ImportedContracts
                .SelectMany(contract => contract.EntityKeys)
                .Where(key => string.Equals(key.Entity, source.Entity, StringComparison.Ordinal))
                .SelectMany(key => key.KeyFields)
                .Any(candidate => string.Equals(candidate.Name, field.FieldName, StringComparison.Ordinal));
            if (!isField && !isKey)
                Report(context, domain,
                    $"View '{view.Name}' field '{field.Name}' reads '{source.Entity}.{field.FieldName}', which is not an exported field of '{source.Entity}'.",
                    DomainModelDiagnosticCodes.ViewUnknownField);
        }
    }

    private static void Report(
        AnalysisContext context,
        Domain domain,
        string message,
        string code) =>
        context.ReportError(domain, message, code);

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
}
