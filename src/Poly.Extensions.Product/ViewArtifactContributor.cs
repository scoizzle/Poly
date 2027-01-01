using System.Text;
using System.Text.Json;

using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Extensions.CSharp;
using Poly.Extensions.Http;
using Poly.Extensions.Storage;

namespace Poly.Extensions.Product;

/// <summary>
/// Emits the C# view DTO records and, for a view-only HTTP composition domain, its HTTP contract
/// model. The analyzer owns view validation; this contributor resolves the imported producer
/// field types into the generated DTO shapes and records the GET contract the workspace host
/// maps directly from producer projections.
/// </summary>
public sealed class ViewArtifactContributor : IArtifactContributor {
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal) {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class",
        "const", "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event",
        "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach", "goto", "if",
        "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace", "new",
        "null", "object", "operator", "out", "override", "params", "private", "protected", "public",
        "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static",
        "string", "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong",
        "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
    };

    private static readonly HashSet<string> SystemTypeNames = new(StringComparer.Ordinal) {
        "DateTime", "DateTimeOffset", "DateOnly", "TimeOnly", "TimeSpan", "Guid",
    };

    public ArtifactContribution Contribute(Domain domain, AnalysisResult analysis, ArtifactCatalog catalog) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(catalog);

        var routedActions = RoutedActions(domain);
        var publicViews = domain.Views.Where(view => view.Visibility == Visibility.Public).ToList();
        var publicHubs = domain.Hubs.Where(hub => hub.Visibility == Visibility.Public).ToList();
        var publicPorts = domain.Ports.Where(port => port.Visibility == Visibility.Public).ToList();
        if (publicViews.Count == 0 && routedActions.Count == 0 && publicHubs.Count == 0 && publicPorts.Count == 0)
            return ArtifactContribution.From([]);

        if (analysis.GetMetadata<StorageMappingMetadata>(domain) is not null) {
            var firstView = publicViews.FirstOrDefault();
            var owner = firstView is not null ? $"view '{firstView.Name}'"
                : routedActions.Count > 0 ? $"action route '{routedActions[0].Action.Name}'"
                : domain.Hubs.Count > 0 ? $"hub '{domain.Hubs[0].Name}'"
                : $"port '{domain.Ports[0].Name}'";
            return ArtifactContribution.Refused(new ArtifactRefusal(
                $"Domain '{domain.Name}' declares {owner} alongside storage metadata; "
                + "composition domains must not declare persistence or a storage provider.",
                $"{domain.Name}/{firstView?.Name ?? routedActions[0].Action.Name}",
                domain.Location));
        }

        var resolvedViews = publicViews.Select(view => ResolveView(domain, view)).ToList();
        var artifacts = new List<Artifact>();
        if (resolvedViews.Count > 0) {
            artifacts.Add(ContributedFile.Create(
                domain,
                $"{domain.Name}Views.cs",
                WriteViewsSource(domain, resolvedViews),
                nameof(ViewArtifactContributor)));
        }
        if (publicHubs.Any(hub => hub.Presence is not null)) {
            artifacts.Add(ContributedFile.Create(
                domain,
                $"{domain.Name}Hubs.cs",
                WriteHubsSource(domain),
                nameof(ViewArtifactContributor)));
        }

        var http = analysis.GetMetadata<HttpSurfaceMetadata>(domain) is not null;
        if (http) {
            catalog.DeclareType(HttpContractModel.ArtifactType, mayPointAt: []);
            artifacts.Add(new Artifact(
                new ArtifactDescriptor(
                    ArtifactId.Create([domain.Name, "http-contract"], HttpContractModel.ArtifactType),
                    HttpContractModel.Producer,
                    []),
                BuildHttpContract(domain, analysis, resolvedViews, routedActions, publicPorts, catalog)));
        }
        return ArtifactContribution.From(artifacts);
    }

    private sealed record RoutedAction(Entity Entity, Action Action, ActionRoute Route);

    private static IReadOnlyList<RoutedAction> RoutedActions(Domain domain) {
        var result = new List<RoutedAction>();
        foreach (var entity in domain.Types.OfType<Entity>().Where(entity => entity.Visibility == Visibility.Public)) {
            var actions = entity.InitialStage is { } initial
                ? entity.Actions.Concat(initial.Actions)
                : entity.Actions;
            foreach (var action in actions) {
                if (action.Route is { } route && action.Visibility == Visibility.Public)
                    result.Add(new RoutedAction(entity, action, route));
            }
        }
        return result;
    }

    private sealed record ResolvedField(
        ViewField Field,
        string TypeName,
        bool IsOptional,
        ImportedContract? Contract);

    private sealed record ResolvedView(DomainView View, IReadOnlyList<ResolvedField> Fields);

    private static ResolvedView ResolveView(Domain domain, DomainView view) {
        var sources = view.Sources.ToDictionary(source => source.Name, StringComparer.Ordinal);
        var fields = new List<ResolvedField>(view.Fields.Count);
        foreach (var field in view.Fields) {
            if (!sources.TryGetValue(field.SourceName, out var source))
                throw new InvalidOperationException(
                    $"View '{domain.Name}.{view.Name}' field '{field.Name}' references undeclared source '{field.SourceName}'.");
            if (!TryResolveContractField(domain, source, field.FieldName, out var contract, out var typeName, out var optional, out var isEnum))
                throw new InvalidOperationException(
                    $"View '{domain.Name}.{view.Name}' field '{field.Name}' cannot resolve '{source.Entity}.{field.FieldName}' on any imported contract.");
            if (!ContractValueShape.IsBuiltInClrType(typeName)
                && !isEnum
                && !contract.Types.Any(item => string.Equals(item.Name, typeName, StringComparison.Ordinal))) {
                throw new InvalidOperationException(
                    $"View '{domain.Name}.{view.Name}' field '{field.Name}' has type '{typeName}', which is not a built-in scalar, imported enum or imported value type of contract '{contract.Name}'.");
            }
            fields.Add(new ResolvedField(field, typeName, optional, contract));
        }
        return new ResolvedView(view, fields);
    }

    private static bool TryResolveContractField(
        Domain domain,
        ViewSource source,
        string fieldName,
        out ImportedContract contract,
        out string typeName,
        out bool isOptional,
        out bool isEnum) {
        foreach (var candidate in domain.ImportedContracts) {
            var surface = candidate.EntitySurfaces.FirstOrDefault(item =>
                string.Equals(item.Entity, source.Entity, StringComparison.Ordinal));
            var exportedField = surface?.Fields.FirstOrDefault(item =>
                string.Equals(item.Name, fieldName, StringComparison.Ordinal));
            if (exportedField is not null) {
                var resolvedName = exportedField.TypeName;
                contract = candidate;
                typeName = resolvedName;
                isOptional = exportedField.IsOptional;
                isEnum = candidate.Enums.Any(item => string.Equals(item.Name, resolvedName, StringComparison.Ordinal));
                return true;
            }
            var key = candidate.EntityKeys.FirstOrDefault(item =>
                string.Equals(item.Entity, source.Entity, StringComparison.Ordinal));
            var keyField = key?.KeyFields.FirstOrDefault(item =>
                string.Equals(item.Name, fieldName, StringComparison.Ordinal));
            if (keyField is not null) {
                var resolvedName = keyField.TypeName;
                contract = candidate;
                typeName = resolvedName;
                isOptional = false;
                isEnum = candidate.Enums.Any(item => string.Equals(item.Name, resolvedName, StringComparison.Ordinal));
                return true;
            }
        }
        contract = null!;
        typeName = "";
        isOptional = false;
        isEnum = false;
        return false;
    }

    private static string WriteViewsSource(Domain domain, IReadOnlyList<ResolvedView> views) {
        var records = new List<string>();
        var usesSystem = views.SelectMany(view => view.Fields)
            .Any(field => ContractValueShape.IsBuiltInClrType(field.TypeName)
                && SystemTypeNames.Contains(ContractValueShape.ClrTypeName(field.TypeName)));
        foreach (var resolved in views) {
            var parameters = new List<string>();
            foreach (var field in resolved.Fields) {
                var type = DtoType(field);
                if (field.IsOptional)
                    type += "?";
                parameters.Add($"{type} {EscapeIdentifier(DomainTypeMapping.ToPascalCase(field.Field.Name))}");
            }
            records.Add($"public sealed record {EscapeIdentifier(resolved.View.Name)}({string.Join(", ", parameters)});");
        }

        var builder = new StringBuilder();
        builder.Append("// <auto-generated/>\n");
        builder.Append("#nullable enable\n\n");
        if (usesSystem)
            builder.Append("using System;\n\n");
        builder.Append("namespace ").Append(CSharpEmit.CSharpNamespace(domain)).Append(";\n\n");
        for (var index = 0; index < records.Count; index++) {
            builder.Append(records[index]).Append('\n');
            if (index < records.Count - 1)
                builder.Append('\n');
        }
        return builder.ToString();
    }

    private static string WriteHubsSource(Domain domain) {
        var builder = new StringBuilder();
        builder.Append("// <auto-generated/>\n");
        builder.Append("#nullable enable\n\n");
        builder.Append("namespace ").Append(CSharpEmit.CSharpNamespace(domain)).Append(";\n\n");
        foreach (var hub in domain.Hubs.Where(hub => hub.Visibility == Visibility.Public)) {
            if (hub.Presence is not { } presence)
                continue;
            var parameters = new List<string>();
            foreach (var field in presence.Fields)
                parameters.Add($"{HubFieldDtoType(domain, field.Type)} {EscapeIdentifier(DomainTypeMapping.ToPascalCase(field.Name))}");
            parameters.Add($"string ConnectionId");
            builder.Append($"public sealed record {EscapeIdentifier(presence.Name)}({string.Join(", ", parameters)});\n");
        }
        return builder.ToString();
    }

    private static string HubFieldDtoType(Domain domain, DomainTypeReference reference) {
        var typeName = reference.TypeName;
        if (ContractValueShape.IsBuiltInClrType(typeName))
            return ContractValueShape.ClrTypeName(typeName);
        if (domain.Types.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal)))
            return $"global::{CSharpEmit.CSharpNamespace(domain)}.{EscapeIdentifier(typeName)}";
        foreach (var contract in domain.ImportedContracts) {
            if (contract.Enums.Any(item => string.Equals(item.Name, typeName, StringComparison.Ordinal))
                || contract.Types.Any(item => string.Equals(item.Name, typeName, StringComparison.Ordinal))) {
                var owner = Escape(DomainTypeMapping.ToPascalCase(contract.SourceIdentifier));
                return $"global::Poly.Generated.{owner}.{EscapeIdentifier(ContractValueShape.ClrTypeName(typeName))}";
            }
        }
        throw new InvalidOperationException(
            $"Hub field type '{typeName}' in domain '{domain.Name}' is not a built-in scalar, enum or value type.");
    }

    private static string DtoType(ResolvedField field) {
        if (ContractValueShape.IsBuiltInClrType(field.TypeName))
            return ContractValueShape.ClrTypeName(field.TypeName);
        var contract = field.Contract
            ?? throw new InvalidOperationException(
                $"View field type '{field.TypeName}' is neither a built-in scalar nor an imported contract type.");
        var owner = Escape(DomainTypeMapping.ToPascalCase(contract.SourceIdentifier));
        return $"global::Poly.Generated.{owner}.{EscapeIdentifier(ContractValueShape.ClrTypeName(field.TypeName))}";
    }

    private static HttpContractModel BuildHttpContract(
        Domain domain,
        AnalysisResult analysis,
        IReadOnlyList<ResolvedView> views,
        IReadOnlyList<RoutedAction> routedActions,
        IReadOnlyList<DomainPort> ports,
        ArtifactCatalog catalog) {
        var types = new List<HttpContractType>();
        var typeKeys = new HashSet<(string Domain, string Name)>();
        void AddType(HttpContractType type) {
            if (!typeKeys.Add((type.Domain, type.Name)))
                return;
            types.Add(type);
        }

        foreach (var resolved in views) {
            var properties = resolved.Fields
                .Select(field => new HttpContractProperty(
                    JsonNamingPolicy.CamelCase.ConvertName(DomainTypeMapping.ToPascalCase(field.Field.Name)),
                    HttpFieldType(field)))
                .ToList();
            AddType(new HttpContractType(
                domain.Name,
                resolved.View.Name,
                HttpContractTypeKind.Record,
                properties,
                []));
        }

        AddType(MinimalApiGenerator.ProblemContractType());

        var pending = new Queue<(ImportedContract? Contract, string TypeName)>();
        var queued = new HashSet<(string Owner, string TypeName)>();
        void Enqueue(ImportedContract? contract, string typeName) {
            if (ContractValueShape.IsBuiltInClrType(typeName))
                return;
            var owner = contract?.Name ?? domain.Name;
            if (queued.Add((owner, typeName)))
                pending.Enqueue((contract, typeName));
        }
        foreach (var resolved in views) {
            foreach (var field in resolved.Fields)
                Enqueue(field.Contract, field.TypeName);
        }

        var localValues = domain.Types.OfType<ValueType>()
            .ToDictionary(type => type.Name, StringComparer.Ordinal);
        var localEnums = domain.Types.OfType<EnumType>()
            .ToDictionary(type => type.Name, StringComparer.Ordinal);

        var operations = new List<HttpContractOperation>();
        foreach (var resolved in views) {
            var codes = new SortedSet<string>(StringComparer.Ordinal);
            var failures = new List<HttpContractFailure>();
            string? notFoundNull = null;
            if (resolved.View.NotFoundNull) {
                notFoundNull = ModeledFailureContract.ViewNotFoundCode(domain, resolved.View);
                var (status, alias) = ModeledFailureContract.ViewNotFound(domain, resolved.View);
                codes.Add(notFoundNull);
                failures.Add(new HttpContractFailure(notFoundNull, status, alias));
            }
            AddFailureMappings(codes, failures, resolved.View.Failures);
            operations.Add(new HttpContractOperation(
                $"{DomainStem(domain.Name)}Get{resolved.View.Name}Async",
                "GET",
                resolved.View.RoutePath,
                resolved.View.Parameters
                    .Select(parameter => new HttpContractParameter(
                        parameter.Name,
                        ContractValueShape.ClrTypeName(parameter.Type.TypeName)))
                    .ToList(),
                null,
                notFoundNull is null ? resolved.View.Name : resolved.View.Name + "?",
                200,
                notFoundNull,
                [.. codes]) {
                Failures = OrderedFailures(failures),
            });
        }

        foreach (var routed in routedActions) {
            var action = routed.Action;
            var placeholders = ExtractPlaceholders(routed.Route.Path);
            var createBindings = new Dictionary<string, (string TypeName, IReadOnlyList<Constraint>? Constraints)>(
                StringComparer.Ordinal);
            var effectiveProperties = DirectRelationshipFacts.GetProperties(domain, routed.Entity, analysis);
            if (analysis.GetStructure(routed.Entity) is { } structure) {
                foreach (var slot in structure.CreateSlots.Where(slot =>
                    slot.Kind == CreateSlotKind.Required && slot.Default is null)) {
                    var property = effectiveProperties.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, slot.Name, StringComparison.Ordinal));
                    createBindings[slot.Name] = (slot.Type.TypeName, property?.Constraints);
                }
            }
            var actionBindings = action.Parameters.ToDictionary(
                parameter => parameter.Name,
                parameter => parameter.Type.TypeName,
                StringComparer.Ordinal);
            var pathParameters = new List<HttpContractParameter>();
            foreach (var placeholder in placeholders) {
                if (actionBindings.TryGetValue(placeholder, out var actionType)) {
                    var parameter = action.Parameters.First(p => p.Name == placeholder);
                    var clrType = HttpScalarType(actionType);
                    Enqueue(null, actionType);
                    pathParameters.Add(new HttpContractParameter(
                        placeholder, clrType, BuildContractConstraints(parameter.Constraints, clrType)));
                }
                else if (createBindings.TryGetValue(placeholder, out var createBinding)) {
                    var clrType = HttpScalarType(createBinding.TypeName);
                    Enqueue(null, createBinding.TypeName);
                    pathParameters.Add(new HttpContractParameter(
                        placeholder, clrType,
                        createBinding.Constraints is null ? null : BuildContractConstraints(createBinding.Constraints, clrType)));
                }
                else {
                    throw new InvalidOperationException(
                        $"Action route '{routed.Entity.Name}.{action.Name}' placeholder '{placeholder}' binds no parameter.");
                }
            }
            var bodyParameters = action.Parameters.Where(parameter =>
                !placeholders.Contains(parameter.Name, StringComparer.Ordinal)).ToList();
            string? requestType = null;
            foreach (var body in bodyParameters) {
                requestType = HttpFieldTypeForType(body.Type.TypeName);
                Enqueue(null, body.Type.TypeName);
            }
            string? responseType = null;
            string? notFoundNull = null;
            var actionCodes = new SortedSet<string>(StringComparer.Ordinal);
            var actionFailures = new List<HttpContractFailure>();
            if (action.Result.Members.Count > 0) {
                var view = domain.Views.First(candidate =>
                    candidate.Visibility == Visibility.Public
                    && string.Equals(candidate.Name, action.Result.Members[0].Type.TypeName, StringComparison.Ordinal));
                if (view.NotFoundNull) {
                    notFoundNull = ModeledFailureContract.ViewNotFoundCode(domain, view);
                    var (status, alias) = ModeledFailureContract.ViewNotFound(domain, view, routed.Route.Failures);
                    actionCodes.Add(notFoundNull);
                    actionFailures.Add(new HttpContractFailure(notFoundNull, status, alias));
                }
                responseType = notFoundNull is null ? view.Name : view.Name + "?";
            }
            AddFailureMappings(actionCodes, actionFailures, routed.Route.Failures);
            AddActorAuthorizationCodes(domain, action, actionCodes);
            var operationId = $"{DomainStem(domain.Name)}{routed.Entity.Name}{DomainTypeMapping.ToPascalCase(action.Name)}Async";
            operations.Add(new HttpContractOperation(
                operationId,
                routed.Route.Method,
                routed.Route.Path,
                pathParameters,
                requestType,
                responseType,
                responseType is null ? 204 : 200,
                notFoundNull,
                [.. actionCodes]) {
                Failures = OrderedFailures(actionFailures),
            });
        }

        foreach (var port in ports) {
            foreach (var operation in port.Operations) {
                var placeholders = ExtractPlaceholders(operation.Path);
                var pathParameters = new List<HttpContractParameter>();
                foreach (var placeholder in placeholders) {
                    var parameter = operation.Parameters.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, placeholder, StringComparison.Ordinal));
                    if (parameter is null)
                        continue;
                    pathParameters.Add(new HttpContractParameter(
                        placeholder, HttpScalarType(parameter.Type.TypeName)));
                }
                var body = operation.Parameters.FirstOrDefault(parameter =>
                    !placeholders.Contains(parameter.Name, StringComparer.Ordinal));
                string? requestType = null;
                if (body is not null) {
                    requestType = HttpFieldTypeForType(body.Type.TypeName);
                    Enqueue(null, body.Type.TypeName);
                }
                var responseType = HttpFieldTypeForType(operation.ResultType.TypeName);
                Enqueue(null, operation.ResultType.TypeName);
                var failureCodes = new SortedSet<string>(StringComparer.Ordinal) {
                    $"{domain.Name}.{port.Name}.{operation.Name}.MissingHandler",
                };
                if (body is not null) {
                    failureCodes.Add($"{domain.Name}.{port.Name}.{operation.Name}.Required");
                    var bodyType = domain.Types.OfType<ValueType>().First(type =>
                        string.Equals(type.Name, body.Type.TypeName, StringComparison.Ordinal));
                    foreach (var property in bodyType.Properties) {
                        var clrType = ContractValueShape.IsBuiltInClrType(property.Type.TypeName)
                            ? ContractValueShape.ClrTypeName(property.Type.TypeName)
                            : property.Type.TypeName;
                        var propertyCode = $"{domain.Name}.{port.Name}.{operation.Name}.{property.Name}";
                        if (clrType is "string" or "byte[]")
                            failureCodes.Add($"{propertyCode}.Required");
                        foreach (var constraint in property.Constraints) {
                            switch (constraint) {
                                case LengthConstraint:
                                    failureCodes.Add($"{propertyCode}.Length");
                                    break;
                                case PatternConstraint:
                                    failureCodes.Add($"{propertyCode}.Pattern");
                                    break;
                                case RangeConstraint:
                                    failureCodes.Add($"{propertyCode}.Range");
                                    break;
                            }
                        }
                    }
                }
                operations.Add(new HttpContractOperation(
                    $"{DomainStem(domain.Name)}{DomainTypeMapping.ToPascalCase(port.Name)}{DomainTypeMapping.ToPascalCase(operation.Name)}Async",
                    operation.Method,
                    operation.Path,
                    pathParameters,
                    requestType,
                    responseType,
                    200,
                    null,
                    [.. failureCodes]) {
                    Failures = [.. failureCodes.Select(code => new HttpContractFailure(code))],
                });
            }
        }

        var hubs = new List<HttpContractHub>();
        foreach (var hub in domain.Hubs.Where(hub => hub.Visibility == Visibility.Public)) {
            var hubUsesActor = HubAuthorizationFacts.UsesActor(hub);
            var methods = new List<HttpContractHubMethod>();
            foreach (var subscription in hub.Subscriptions) {
                var methodParameters = new List<HttpContractParameter>();
                foreach (var field in subscription.Parameters) {
                    var type = HttpHubFieldType(domain, field.Type.TypeName);
                    methodParameters.Add(new HttpContractParameter(field.Name, type));
                    Enqueue(null, field.Type.TypeName);
                }
                var subscriptionCodes = HubAuthorizationFacts.RequirementCodes(
                    domain, $"{hub.Name}.{subscription.Name}", subscription.Requires);
                var subscriptionSingle = subscription.Requires.Count == 1 ? subscriptionCodes[0] : null;
                methods.Add(new HttpContractHubMethod(
                    subscription.Name, subscription.Subscribe ? "subscribe" : "unsubscribe", methodParameters) {
                    Policies = HubAuthorizationFacts.PolicyNames(domain, subscription.Requires),
                    FailureCodes = subscriptionCodes,
                    UnauthenticatedCode = subscriptionSingle,
                    ForbiddenCode = subscriptionSingle,
                });
            }
            var messages = new List<HttpContractHubMessage>();
            foreach (var notice in hub.Notices) {
                var payload = new List<HttpContractParameter>();
                foreach (var field in notice.Fields) {
                    payload.Add(new HttpContractParameter(field.Name, HttpHubFieldType(domain, field.Type.TypeName)));
                    Enqueue(null, field.Type.TypeName);
                }
                messages.Add(new HttpContractHubMessage(notice.Name, payload));
            }
            if (hub.Presence is { } presence) {
                var keyField = presence.Fields.First(field => string.Equals(field.Name, presence.KeyField, StringComparison.Ordinal));
                var actor = presence.Fields.First(field => string.Equals(field.Name, "actorName", StringComparison.Ordinal));
                var proposing = presence.Fields.First(field => string.Equals(field.Name, "proposing", StringComparison.Ordinal));
                var keyType = HttpHubFieldType(domain, keyField.Type.TypeName);
                var actorType = HttpHubFieldType(domain, actor.Type.TypeName);
                var proposingType = HttpHubFieldType(domain, proposing.Type.TypeName);
                foreach (var field in presence.Fields)
                    Enqueue(null, field.Type.TypeName);
                AddType(new HttpContractType(
                    domain.Name,
                    presence.Name,
                    HttpContractTypeKind.Record,
                    [.. presence.Fields.Select(field => new HttpContractProperty(
                            JsonNamingPolicy.CamelCase.ConvertName(DomainTypeMapping.ToPascalCase(field.Name)),
                            HttpHubFieldType(domain, field.Type.TypeName)))
                        .Append(new HttpContractProperty("connectionId", "string"))],
                    []));
                var presenceCodes = HubAuthorizationFacts.RequirementCodes(
                    domain, $"{hub.Name}.{presence.Name}", presence.Requires);
                var presencePolicies = HubAuthorizationFacts.PolicyNames(domain, presence.Requires);
                string? presenceSingle = presence.Requires.Count == 1 ? presenceCodes[0] : null;
                string? presenceUnauthenticated = presenceSingle;
                string? presenceForbidden = presenceSingle;
                var joinCodes = presenceCodes;
                string? joinUnauthenticated = presenceSingle;
                if (hubUsesActor && presence.Requires.Count == 0) {
                    var connectCode = HubAuthorizationFacts.ConnectUnauthenticatedCode(domain, hub);
                    joinCodes = [connectCode];
                    joinUnauthenticated = connectCode;
                }
                // An actor-backed hub derives the presence actor identity from the authenticated
                // principal, so the client no longer supplies actorName on Join (#1504 slice 6b).
                var joinFields = hubUsesActor
                    ? presence.Fields.Where(field => !string.Equals(field.Name, "actorName", StringComparison.Ordinal))
                    : presence.Fields;
                methods.Add(new HttpContractHubMethod(
                    "Join", "presence",
                    [
                        .. joinFields.Select(field => new HttpContractParameter(
                            field.Name, HttpHubFieldType(domain, field.Type.TypeName))),
                    ]) {
                    Policies = presencePolicies,
                    FailureCodes = joinCodes,
                    UnauthenticatedCode = joinUnauthenticated,
                    ForbiddenCode = presenceForbidden,
                });
                methods.Add(new HttpContractHubMethod(
                    "SetProposing", "presence",
                    [new HttpContractParameter(presence.KeyField, keyType),
                     new HttpContractParameter(proposing.Name, proposingType)]) {
                    Policies = presencePolicies,
                    FailureCodes = presenceCodes,
                    UnauthenticatedCode = presenceUnauthenticated,
                    ForbiddenCode = presenceForbidden,
                });
                methods.Add(new HttpContractHubMethod(
                    "Leave", "presence", [new HttpContractParameter(presence.KeyField, keyType)]) {
                    Policies = presencePolicies,
                    FailureCodes = presenceCodes,
                    UnauthenticatedCode = presenceUnauthenticated,
                    ForbiddenCode = presenceForbidden,
                });
                methods.Add(new HttpContractHubMethod(
                    "GetPresence", "presence", [new HttpContractParameter(presence.KeyField, keyType)],
                    presence.Name + "[]") {
                    Policies = presencePolicies,
                    FailureCodes = presenceCodes,
                    UnauthenticatedCode = presenceUnauthenticated,
                    ForbiddenCode = presenceForbidden,
                });
                messages.Add(new HttpContractHubMessage(
                    "Presence",
                    [new HttpContractParameter(presence.KeyField, keyType),
                     new HttpContractParameter("entries", presence.Name + "[]")]));
            }
            var hubCodes = HubAuthorizationFacts.RequirementCodes(domain, hub.Name, hub.Requires);
            if (hubUsesActor) {
                var allCodes = new SortedSet<string>(StringComparer.Ordinal);
                if (hubCodes.Count == 0)
                    allCodes.Add(HubAuthorizationFacts.ConnectUnauthenticatedCode(domain, hub));
                foreach (var code in hubCodes)
                    allCodes.Add(code);
                foreach (var method in methods)
                    foreach (var code in method.FailureCodes)
                        allCodes.Add(code);
                hubCodes = [.. allCodes];
            }
            hubs.Add(new HttpContractHub(hub.Name, hub.Path, methods, messages) {
                RequiresAuthentication = hubUsesActor,
                Policies = HubAuthorizationFacts.PolicyNames(domain, hub.Requires),
                FailureCodes = hubCodes,
                UnauthenticatedCode = hubUsesActor ? HubAuthorizationFacts.ConnectUnauthenticatedCode(domain, hub) : null,
                ForbiddenCode = hubUsesActor ? HubAuthorizationFacts.ConnectForbiddenCode(domain, hub) : null,
            });
        }

        // Walk view field and request payload types into manifest schema records/enums.
        while (pending.Count > 0) {
            var (contract, typeName) = pending.Dequeue();
            if (contract is not null) {
                if (contract.Enums.FirstOrDefault(item =>
                        string.Equals(item.Name, typeName, StringComparison.Ordinal)) is { } enumType) {
                    AddType(new HttpContractType(
                        contract.SourceIdentifier,
                        enumType.Name,
                        HttpContractTypeKind.Enum,
                        [],
                        [.. enumType.MemberNames]));
                    continue;
                }
                if (contract.Types.FirstOrDefault(item =>
                        string.Equals(item.Name, typeName, StringComparison.Ordinal)) is { } valueType) {
                    var properties = ContractValueShape.Members(contract, valueType)
                        .Select(member => {
                            Enqueue(contract, member.TypeName);
                            var declared = valueType.Properties.FirstOrDefault(property =>
                                string.Equals(property.Name, member.DomainName, StringComparison.Ordinal));
                            var clrType = ContractValueShape.ClrTypeName(member.TypeName);
                            return new HttpContractProperty(
                                JsonNamingPolicy.CamelCase.ConvertName(member.Name),
                                clrType,
                                declared is null ? null : ContractDefault(domain, declared),
                                declared is null ? null : BuildContractConstraints(declared.Constraints, clrType));
                        })
                        .ToList();
                    AddType(new HttpContractType(
                        contract.SourceIdentifier,
                        valueType.Name,
                        HttpContractTypeKind.Record,
                        properties,
                        []));
                    continue;
                }
                if (contract.EntityKeys.FirstOrDefault(key =>
                        string.Equals(key.ReferenceTypeName, typeName, StringComparison.Ordinal)) is { } entityKey) {
                    var properties = ContractValueShape.EntityReferenceMembers(contract, entityKey)
                        .Select(member => {
                            Enqueue(contract, member.TypeName);
                            return new HttpContractProperty(
                                JsonNamingPolicy.CamelCase.ConvertName(member.Name),
                                ContractValueShape.ClrTypeName(member.TypeName),
                                null);
                        })
                        .ToList();
                    AddType(new HttpContractType(
                        contract.SourceIdentifier,
                        entityKey.ReferenceTypeName,
                        HttpContractTypeKind.Record,
                        properties,
                        []));
                }
                continue;
            }
            if (localEnums.TryGetValue(typeName, out var localEnum)) {
                AddType(new HttpContractType(
                    domain.Name,
                    localEnum.Name,
                    HttpContractTypeKind.Enum,
                    [],
                    [.. localEnum.MemberNames]));
                continue;
            }
            if (localValues.TryGetValue(typeName, out var localValue)) {
                var properties = new List<HttpContractProperty>();
                foreach (var property in localValue.Properties) {
                    var clrType = ContractValueShape.IsBuiltInClrType(property.Type.TypeName)
                        ? ContractValueShape.ClrTypeName(property.Type.TypeName)
                        : property.Type.TypeName;
                    properties.Add(new HttpContractProperty(
                        JsonNamingPolicy.CamelCase.ConvertName(DomainTypeMapping.ToPascalCase(property.Name)),
                        clrType,
                        ContractDefault(domain, property),
                        BuildContractConstraints(property.Constraints, clrType)));
                    Enqueue(null, property.Type.TypeName);
                }
                AddType(new HttpContractType(
                    domain.Name,
                    localValue.Name,
                    HttpContractTypeKind.Record,
                    properties,
                    []));
                continue;
            }
            foreach (var candidate in domain.ImportedContracts) {
                if (candidate.Types.Any(item => string.Equals(item.Name, typeName, StringComparison.Ordinal))
                    || candidate.Enums.Any(item => string.Equals(item.Name, typeName, StringComparison.Ordinal))
                    || candidate.EntityKeys.Any(key => string.Equals(key.ReferenceTypeName, typeName, StringComparison.Ordinal))) {
                    Enqueue(candidate, typeName);
                    break;
                }
            }
        }


        return new HttpContractModel(
            domain.Name,
            CSharpEmit.CSharpNamespace(domain),
            types,
            operations) {
            Hubs = hubs,
            Messages = HttpContractMessagesFacts.Build(domain, domain.Name, catalog),
        };
    }

    private static string HttpHubFieldType(Domain domain, string typeName) =>
        ContractValueShape.IsBuiltInClrType(typeName)
            ? ContractValueShape.ClrTypeName(typeName)
            : typeName;

    /// <summary>
    /// Adds the model-derived auth failure codes of actor-using producer actions invoked by a
    /// routed composition action so 401/403 ProblemDetails codes match the manifest/OpenAPI (#1504 slice 6a).
    /// </summary>
    private static void AddActorAuthorizationCodes(Domain domain, Action action, ISet<string> codes) {
        var invoked = new HashSet<string>(StringComparer.Ordinal);
        void Walk(Effect effect) {
            if (effect is InvokeActionEffect invoke)
                invoked.Add(invoke.ActionName);
            foreach (var child in effect.Children)
                if (child is Effect nested)
                    Walk(nested);
        }
        foreach (var effect in action.Effects)
            Walk(effect);
        if (invoked.Count == 0)
            return;
        foreach (var contract in domain.ImportedContracts) {
            var producer = string.IsNullOrWhiteSpace(contract.SourceIdentifier)
                ? contract.Name
                : contract.SourceIdentifier;
            foreach (var surface in contract.EntitySurfaces) {
                foreach (var candidate in surface.Actions) {
                    if (!candidate.UsesActor || !invoked.Contains(candidate.Name))
                        continue;
                    var actionPath = $"{surface.Entity}.{candidate.Name}";
                    codes.Add(FailureCodes.At(producer, actionPath, FailureKind.Unauthenticated));
                    foreach (var precondition in candidate.Preconditions) {
                        var name = PolicyNegation.TryGetNegated(precondition.Name, out var real)
                            ? real
                            : precondition.Name;
                        codes.Add(FailureCodes.Element(producer, actionPath, name));
                    }
                }
            }
        }
    }

    private static void AddFailureMappings(
        SortedSet<string> codes,
        List<HttpContractFailure> failures,
        IReadOnlyList<FailureContractEntry>? entries) {
        if (entries is null)
            return;
        foreach (var entry in entries) {
            codes.Add(entry.Code);
            var index = failures.FindIndex(candidate =>
                string.Equals(candidate.Code, entry.Code, StringComparison.Ordinal));
            if (index < 0) {
                failures.Add(new HttpContractFailure(entry.Code, entry.Status, entry.Alias, entry.Message?.Text));
                continue;
            }
            var existing = failures[index];
            failures[index] = existing with {
                Status = entry.Status ?? existing.Status,
                Alias = entry.Alias ?? existing.Alias,
                Message = entry.Message?.Text ?? existing.Message,
            };
        }
    }

    private static IReadOnlyList<HttpContractFailure> OrderedFailures(List<HttpContractFailure> failures) =>
        [.. failures
            .OrderBy(failure => failure.Code, StringComparer.Ordinal)
            .ThenBy(failure => failure.Alias ?? "", StringComparer.Ordinal)];

    private static IReadOnlyList<string> ExtractPlaceholders(string path) {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        while (index < path.Length) {
            var open = path.IndexOf('{', index);
            if (open < 0)
                break;
            var close = path.IndexOf('}', open + 1);
            if (close < 0)
                break;
            var name = path[(open + 1)..close];
            if (seen.Add(name))
                result.Add(name);
            index = close + 1;
        }
        return result;
    }

    private static string HttpScalarType(string typeName) {
        if (!ContractValueShape.IsBuiltInClrType(typeName))
            return HttpFieldTypeForType(typeName);
        var clr = ContractValueShape.ClrTypeName(typeName);
        if (clr == "byte[]")
            throw new InvalidOperationException($"Route parameter type '{typeName}' has no scalar HTTP mapping.");
        return clr;
    }

    private static string HttpFieldTypeForType(string typeName) =>
        ContractValueShape.IsBuiltInClrType(typeName)
            ? ContractValueShape.ClrTypeName(typeName)
            : typeName;

    private static HttpContractConstraints? BuildContractConstraints(IEnumerable<Constraint> constraints, string clrType) {
        int? minLength = null;
        int? maxLength = null;
        JsonElement? minimum = null;
        JsonElement? maximum = null;
        string? pattern = null;
        foreach (var constraint in constraints) {
            switch (constraint) {
                case LengthConstraint length when clrType == "string":
                    minLength = length.MinLength;
                    maxLength = length.MaxLength;
                    break;
                case RangeConstraint range when clrType is "long" or "int" or "decimal" or "double" or "float" or "short" or "byte":
                    if (range.Minimum is not null)
                        minimum = JsonSerializer.SerializeToElement(range.Minimum);
                    if (range.Maximum is not null)
                        maximum = JsonSerializer.SerializeToElement(range.Maximum);
                    break;
                case PatternConstraint patternConstraint when clrType == "string":
                    pattern = patternConstraint.Pattern;
                    break;
            }
        }
        var result = new HttpContractConstraints(minLength, maxLength, minimum, maximum, pattern);
        return result.IsEmpty ? null : result;
    }

    private static JsonElement? ContractDefault(Domain domain, Property property) {
        var expression = property.Constraints.OfType<DefaultValueConstraint>().FirstOrDefault()?.Expression;
        if (expression is null)
            return null;
        object? value = expression switch {
            Literal literal => literal.Value is char character ? character.ToString() : literal.Value,
            PropertyAccess access when domain.Types.OfType<EnumType>().Any(type =>
                    string.Equals(type.Name, property.Type.TypeName, StringComparison.Ordinal)
                    && type.MemberNames.Contains(access.Name, StringComparer.Ordinal))
                || domain.ImportedContracts.Any(contract => contract.Enums.Any(type =>
                    string.Equals(type.Name, property.Type.TypeName, StringComparison.Ordinal)
                    && type.MemberNames.Contains(access.Name, StringComparer.Ordinal)))
                => access.Name,
            _ => null,
        };
        return value is null ? null : JsonSerializer.SerializeToElement(value);
    }

    private static string HttpFieldType(ResolvedField field) {
        var type = ContractValueShape.ClrTypeName(field.TypeName);
        return field.IsOptional ? type + "?" : type;
    }

    private static string DomainStem(string name) {
        var parts = name.Split(['.', '-', '_', ' '], StringSplitOptions.RemoveEmptyEntries);
        var stem = string.Concat(parts.Select(DomainTypeMapping.ToPascalCase));
        var builder = new StringBuilder(stem.Length);
        foreach (var character in stem) {
            if (char.IsLetterOrDigit(character) || character == '_')
                builder.Append(character);
        }
        if (builder.Length == 0)
            return "Domain";
        return char.IsDigit(builder[0]) ? "D" + builder : builder.ToString();
    }

    private static string EscapeIdentifier(string identifier) =>
        Keywords.Contains(identifier) ? "@" + identifier : identifier;

    private static string Escape(string identifier) {
        if (identifier.Length == 0)
            return "_";
        var builder = new StringBuilder(identifier.Length);
        foreach (var character in identifier)
            builder.Append(char.IsLetterOrDigit(character) || character == '_' ? character : '_');
        var value = builder.ToString();
        if (char.IsDigit(value[0]))
            value = "_" + value;
        return Keywords.Contains(value) ? "@" + value : value;
    }
}
