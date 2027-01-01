using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Runtime.Support;
using Poly.Extensions.CSharp;

namespace Poly.Extensions.Product;

/// <summary>One emitted contract file, relative to the workspace output root.</summary>
public sealed record HttpContractFile(string RelativePath, string Text);

/// <summary>Emits the machine-readable HTTP contract manifest, OpenAPI document and C# API client.</summary>
public static class HttpContractEmitter {
    public const string OperationsPath = "ApiContract/operations.json";
    public const string OpenApiPath = "ApiContract/openapi.json";
    public const string ProjectPath = "ApiClient/ApiClient.csproj";
    public const string ContractsPath = "ApiClient/ApiContracts.g.cs";
    public const string ClientPath = "ApiClient/ApiClient.g.cs";

    private const string ClientNamespace = "Poly.Generated.Client";

    private static readonly Regex TypeIdentifierPattern = new(@"[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);

    private static readonly string[] ErrorStatuses = ["400", "401", "403", "404", "409", "422", "500"];

    private static readonly IReadOnlyDictionary<string, string> ErrorDescriptions =
        new Dictionary<string, string>(StringComparer.Ordinal) {
            ["400"] = "Bad Request",
            ["401"] = "Unauthorized",
            ["403"] = "Forbidden",
            ["404"] = "Not Found",
            ["409"] = "Conflict",
            ["422"] = "Unprocessable Entity",
            ["500"] = "Internal Server Error",
        };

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

    private static readonly HashSet<string> ValueTypeKeywords = new(StringComparer.Ordinal) {
        "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong",
        "float", "double", "decimal", "char", "DateTime", "DateOnly", "TimeOnly", "TimeSpan", "Guid",
    };

    /// <summary>Plans the contract files for the given models; empty when no model is present.</summary>
    public static IReadOnlyList<HttpContractFile> Plan(IReadOnlyList<HttpContractModel> models) {
        ArgumentNullException.ThrowIfNull(models);
        if (models.Count == 0)
            return [];

        var orderedModels = models
            .GroupBy(model => model.Domain, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(model => model.Domain, StringComparer.Ordinal)
            .ToList();

        var entries = new List<TypeEntry>();
        var entryByKey = new Dictionary<(string Domain, string Name, string Shape), TypeEntry>();
        var modelTypeMaps = new List<Dictionary<string, TypeEntry>>();
        for (var modelIndex = 0; modelIndex < orderedModels.Count; modelIndex++) {
            var model = orderedModels[modelIndex];
            var map = new Dictionary<string, TypeEntry>(StringComparer.Ordinal);
            foreach (var type in model.Types) {
                var shape = ShapeKey(type);
                var key = (type.Domain, type.Name, shape);
                if (!entryByKey.TryGetValue(key, out var entry)) {
                    entry = new TypeEntry(type, modelIndex, shape);
                    entries.Add(entry);
                    entryByKey[key] = entry;
                }
                if (!map.TryGetValue(type.Name, out var existing)
                    || (string.Equals(type.Domain, model.Domain, StringComparison.Ordinal)
                        && !string.Equals(existing.Type.Domain, model.Domain, StringComparison.Ordinal)))
                    map[type.Name] = entry;
            }
            modelTypeMaps.Add(map);
        }

        var hasMessages = orderedModels.Any(static model => model.Messages.HasContent);
        var orderedEntries = entries
            .OrderBy(entry => entry.Type.Domain, StringComparer.Ordinal)
            .ThenBy(entry => entry.Type.Name, StringComparer.Ordinal)
            .ThenBy(entry => entry.Shape, StringComparer.Ordinal)
            .ToList();
        foreach (var group in orderedEntries.GroupBy(entry => entry.Type.Name, StringComparer.Ordinal)) {
            var list = group.ToList();
            if (list.Count > 1 || list[0].Type.Name is "PolyApiClient" or "PolyApiException"
                || (hasMessages && list[0].Type.Name is "PolyApiMessages" or "FailureMessageArgument" or "FailureMessageFormat")) {
                foreach (var entry in list)
                    entry.ResolvedName = DomainStem(entry.Type.Domain) + entry.Type.Name;
            }
            else {
                list[0].ResolvedName = list[0].Type.Name;
            }
        }
        var usedNames = new HashSet<string>(StringComparer.Ordinal) { "PolyApiClient", "PolyApiException" };
        if (hasMessages) {
            usedNames.Add("PolyApiMessages");
            usedNames.Add("FailureMessageArgument");
            usedNames.Add("FailureMessageFormat");
        }
        foreach (var entry in orderedEntries) {
            var name = entry.ResolvedName;
            if (!usedNames.Add(name)) {
                var suffix = 2;
                while (!usedNames.Add(name + suffix))
                    suffix++;
                entry.ResolvedName = name + suffix;
            }
        }

        var modelNameMaps = modelTypeMaps
            .Select(map => map.ToDictionary(pair => pair.Key, pair => pair.Value.ResolvedName, StringComparer.Ordinal))
            .ToArray();
        var problemEntry = entries.FirstOrDefault(entry =>
                entry.Type.Name == "Problem" && entry.Type.Domain.Length == 0)
            ?? entries.FirstOrDefault(entry => entry.Type.Name == "Problem");
        var problemName = problemEntry?.ResolvedName ?? "Problem";

        var manifestTypes = entries
            .OrderBy(entry => entry.ResolvedName, StringComparer.Ordinal)
            .Select(entry => ResolveType(entry, modelNameMaps[entry.OwnerModelIndex]))
            .ToList();

        var resolvedOperations = new List<ResolvedOperation>();
        for (var modelIndex = 0; modelIndex < orderedModels.Count; modelIndex++) {
            var model = orderedModels[modelIndex];
            var map = modelNameMaps[modelIndex];
            foreach (var operation in model.Operations) {
                resolvedOperations.Add(new ResolvedOperation(
                    model.Domain,
                    operation.OperationId,
                    operation.Method,
                    operation.Path,
                    operation.PathParameters
                        .Select(parameter => new HttpContractParameter(
                            parameter.Name, RewriteType(parameter.Type, map), parameter.Constraints))
                        .ToList(),
                    RewriteNullableType(operation.Request, map),
                    RewriteNullableType(operation.Response, map),
                    operation.SuccessStatus,
                    operation.NotFoundNullCode,
                    operation.FailureCodes,
                    operation.Failures));
            }
        }
        ResolveOperationIds(resolvedOperations);

        var rawHubs = new List<(string Domain, HttpContractHub Hub, List<ResolvedHubMethod> Methods, List<ResolvedHubMessage> Messages)>();
        for (var modelIndex = 0; modelIndex < orderedModels.Count; modelIndex++) {
            var model = orderedModels[modelIndex];
            var map = modelNameMaps[modelIndex];
            foreach (var hub in model.Hubs) {
                var methods = hub.Methods
                    .Select(method => new ResolvedHubMethod(
                        method.Name,
                        method.Kind,
                        method.Parameters
                            .Select(parameter => new HttpContractParameter(
                                parameter.Name, RewriteType(parameter.Type, map), parameter.Constraints))
                            .ToList(),
                        RewriteNullableType(method.Response, map)) {
                        Policies = method.Policies,
                        FailureCodes = method.FailureCodes,
                        UnauthenticatedCode = method.UnauthenticatedCode,
                        ForbiddenCode = method.ForbiddenCode,
                    })
                    .ToList();
                var hubMessages = hub.Messages
                    .Select(message => new ResolvedHubMessage(
                        message.Name,
                        message.Payload
                            .Select(parameter => new HttpContractParameter(
                                parameter.Name, RewriteType(parameter.Type, map), parameter.Constraints))
                            .ToList()))
                    .ToList();
                rawHubs.Add((model.Domain, hub, methods, hubMessages));
            }
        }
        var resolvedHubs = new List<ResolvedHub>();
        var usedHubBaseNames = new HashSet<string>(StringComparer.Ordinal) {
            "PolyApi", "PolyApiClient", "PolyApiException", "IPolyHubTransport", "PolyHubFailure",
        };
        if (hasMessages)
            usedHubBaseNames.Add("PolyApiMessages");
        foreach (var raw in rawHubs) {
            var duplicateName = rawHubs.Any(other =>
                !string.Equals(other.Domain, raw.Domain, StringComparison.Ordinal)
                && string.Equals(other.Hub.Name, raw.Hub.Name, StringComparison.Ordinal));
            var preferred = duplicateName ? DomainStem(raw.Domain) + raw.Hub.Name : raw.Hub.Name;
            var clientName = preferred;
            for (var suffix = 2; !usedHubBaseNames.Add(clientName); suffix++)
                clientName = preferred + suffix.ToString(CultureInfo.InvariantCulture);
            resolvedHubs.Add(new ResolvedHub(
                raw.Domain, raw.Hub.Name, raw.Hub.Path, clientName, raw.Methods, raw.Messages) {
                RequiresAuthentication = raw.Hub.RequiresAuthentication,
                Policies = raw.Hub.Policies,
                FailureCodes = raw.Hub.FailureCodes,
                UnauthenticatedCode = raw.Hub.UnauthenticatedCode,
                ForbiddenCode = raw.Hub.ForbiddenCode,
            });
        }

        var schemaNames = manifestTypes.Select(type => type.Name).ToHashSet(StringComparer.Ordinal);
        var enumNames = manifestTypes
            .Where(type => type.Kind == HttpContractTypeKind.Enum)
            .Select(type => type.Name)
            .ToHashSet(StringComparer.Ordinal);

        var messages = MergeMessages(orderedModels.Select(static model => model.Messages));

        var files = new List<HttpContractFile> {
            new(OperationsPath, WriteOperationsJson(manifestTypes, resolvedOperations, resolvedHubs, problemName, messages)),
        };
        var hasDuplicateRoute = resolvedOperations
            .GroupBy(operation => (operation.Path, operation.Method))
            .Any(group => group.Count() > 1);
        if (hasDuplicateRoute) {
            var stems = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var domain in resolvedOperations.Select(operation => operation.Domain)
                         .Distinct(StringComparer.Ordinal)
                         .OrderBy(name => name, StringComparer.Ordinal)) {
                var stem = DomainStem(domain);
                if (stems.TryGetValue(stem, out var count))
                    stems[stem] = count + 1;
                else
                    stems[stem] = 1;
                var fileStem = count == 0 ? stem : stem + (count + 1).ToString(CultureInfo.InvariantCulture);
                files.Add(new HttpContractFile(
                    OpenApiPathFor(fileStem),
                    WriteOpenApiJson(
                        manifestTypes,
                        resolvedOperations.Where(operation => string.Equals(operation.Domain, domain, StringComparison.Ordinal)).ToList(),
                        resolvedHubs.Where(hub => string.Equals(hub.Domain, domain, StringComparison.Ordinal)).ToList(),
                        problemName,
                        MergeMessages(orderedModels
                            .Where(model => string.Equals(model.Domain, domain, StringComparison.Ordinal))
                            .Select(static model => model.Messages)))));
            }
        }
        else {
            files.Add(new HttpContractFile(OpenApiPath, WriteOpenApiJson(manifestTypes, resolvedOperations, resolvedHubs, problemName, messages)));
        }
        files.Add(new HttpContractFile(ProjectPath, ProjectSource));
        files.Add(new HttpContractFile(ContractsPath, WriteContractsSource(manifestTypes, schemaNames, enumNames, problemName, messages.HasContent)));
        files.Add(new HttpContractFile(ClientPath, WriteClientSource(resolvedOperations, resolvedHubs, schemaNames, enumNames, problemName, messages)));
        return files;
    }

    /// <summary>The per-domain OpenAPI path used when two domains mount the same method and path.</summary>
    public static string OpenApiPathFor(string domainStem) => $"ApiContract/openapi.{domainStem}.json";

    private sealed class TypeEntry {
        public TypeEntry(HttpContractType type, int ownerModelIndex, string shape) {
            Type = type;
            OwnerModelIndex = ownerModelIndex;
            Shape = shape;
            ResolvedName = type.Name;
        }

        public HttpContractType Type { get; }
        public int OwnerModelIndex { get; }
        public string Shape { get; }
        public string ResolvedName { get; set; }
    }

    private sealed class ResolvedOperation {
        public ResolvedOperation(
            string domain,
            string operationId,
            string method,
            string path,
            IReadOnlyList<HttpContractParameter> pathParameters,
            string? request,
            string? response,
            int successStatus,
            string? notFoundNullCode,
            IReadOnlyList<string> failureCodes,
            IReadOnlyList<HttpContractFailure> failures) {
            Domain = domain;
            OperationId = operationId;
            Method = method;
            Path = path;
            PathParameters = pathParameters;
            Request = request;
            Response = response;
            SuccessStatus = successStatus;
            NotFoundNullCode = notFoundNullCode;
            FailureCodes = failureCodes;
            Failures = failures;
        }

        public string Domain { get; }
        public string OperationId { get; set; }
        public string Method { get; }
        public string Path { get; }
        public IReadOnlyList<HttpContractParameter> PathParameters { get; }
        public string? Request { get; }
        public string? Response { get; }
        public int SuccessStatus { get; }
        public string? NotFoundNullCode { get; }
        public IReadOnlyList<string> FailureCodes { get; }
        public IReadOnlyList<HttpContractFailure> Failures { get; }
    }

    private sealed record ResolvedHubMethod(
        string Name,
        string Kind,
        IReadOnlyList<HttpContractParameter> Parameters,
        string? Response) {
        public IReadOnlyList<string> Policies { get; init; } = [];
        public IReadOnlyList<string> FailureCodes { get; init; } = [];
        public string? UnauthenticatedCode { get; init; }
        public string? ForbiddenCode { get; init; }
    }

    private sealed record ResolvedHubMessage(
        string Name,
        IReadOnlyList<HttpContractParameter> Payload);

    private sealed record ResolvedHub(
        string Domain,
        string Name,
        string Path,
        string ClientName,
        IReadOnlyList<ResolvedHubMethod> Methods,
        IReadOnlyList<ResolvedHubMessage> Messages) {
        public bool RequiresAuthentication { get; init; }
        public IReadOnlyList<string> Policies { get; init; } = [];
        public IReadOnlyList<string> FailureCodes { get; init; } = [];
        public string? UnauthenticatedCode { get; init; }
        public string? ForbiddenCode { get; init; }
    }

    private static string ShapeKey(HttpContractType type) {
        var builder = new StringBuilder();
        builder.Append(type.Kind).Append('|');
        foreach (var member in type.Members)
            builder.Append(member).Append(',');
        builder.Append('|');
        foreach (var property in type.Properties) {
            builder.Append(property.Name).Append(':').Append(property.Type)
                .Append('=').Append(property.Default?.GetRawText() ?? "\0")
                .Append('#').Append(ConstraintsKey(property.Constraints))
                .Append(';');
        }
        return builder.ToString();
    }

    private static string DomainStem(string domain) {
        if (string.IsNullOrWhiteSpace(domain))
            return "Shared";
        var parts = domain.Split(['.', '-', '_', ' '], StringSplitOptions.RemoveEmptyEntries);
        var stem = string.Concat(parts.Select(part =>
            char.ToUpperInvariant(part[0]) + part[1..]));
        var builder = new StringBuilder(stem.Length);
        foreach (var character in stem) {
            if (char.IsLetterOrDigit(character) || character == '_')
                builder.Append(character);
        }
        if (builder.Length == 0)
            return "Shared";
        if (char.IsDigit(builder[0]))
            builder.Insert(0, 'D');
        return builder.ToString();
    }

    private static string ConstraintsKey(HttpContractConstraints? constraints) {
        if (constraints is null || constraints.IsEmpty)
            return "";
        return string.Create(CultureInfo.InvariantCulture,
            $"{constraints.MinLength?.ToString(CultureInfo.InvariantCulture)},{constraints.MaxLength?.ToString(CultureInfo.InvariantCulture)},{constraints.Minimum?.GetRawText()},{constraints.Maximum?.GetRawText()},{constraints.Pattern}");
    }

    private static HttpContractType ResolveType(TypeEntry entry, IReadOnlyDictionary<string, string> nameMap) {
        var type = entry.Type;
        if (type.Kind == HttpContractTypeKind.Enum) {
            return new HttpContractType(
                type.Domain,
                entry.ResolvedName,
                type.Kind,
                [],
                [.. type.Members]);
        }
        var properties = type.Properties
            .Select(property => new HttpContractProperty(
                property.Name,
                RewriteType(property.Type, nameMap),
                property.Default,
                property.Constraints))
            .ToList();
        return new HttpContractType(type.Domain, entry.ResolvedName, type.Kind, properties, []);
    }

    private static string RewriteType(string type, IReadOnlyDictionary<string, string> nameMap) =>
        TypeIdentifierPattern.Replace(type, match =>
            nameMap.TryGetValue(match.Value, out var resolved) ? resolved : match.Value);

    private static string? RewriteNullableType(string? type, IReadOnlyDictionary<string, string> nameMap) =>
        type is null ? null : RewriteType(type, nameMap);

    private static void ResolveOperationIds(List<ResolvedOperation> operations) {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in operations) {
            if (!used.Add(operation.OperationId))
                throw new InvalidOperationException(
                    $"HTTP operation id '{operation.OperationId}' is produced more than once; rename the colliding domain, entity or action.");
        }
    }

    private static string WriteOperationsJson(
        IReadOnlyList<HttpContractType> types,
        IReadOnlyList<ResolvedOperation> operations,
        IReadOnlyList<ResolvedHub> hubs,
        string problemName,
        HttpContractMessages messages) {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonOptions())) {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteString("namespace", ClientNamespace);
            writer.WriteStartArray("types");
            foreach (var type in types) {
                writer.WriteStartObject();
                writer.WriteString("name", type.Name);
                if (type.Kind == HttpContractTypeKind.Enum) {
                    writer.WriteString("kind", "enum");
                    writer.WriteStartArray("members");
                    foreach (var member in type.Members)
                        writer.WriteStringValue(member);
                    writer.WriteEndArray();
                }
                else {
                    writer.WriteStartArray("properties");
                    foreach (var property in type.Properties) {
                        writer.WriteStartObject();
                        writer.WriteString("name", property.Name);
                        writer.WriteString("type", property.Type);
                        if (property.Default is { } defaultValue) {
                            writer.WritePropertyName("default");
                            defaultValue.WriteTo(writer);
                        }
                        WriteManifestConstraints(writer, property.Constraints);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("operations");
            foreach (var operation in operations) {
                writer.WriteStartObject();
                writer.WriteString("operationId", operation.OperationId);
                writer.WriteString("domain", operation.Domain);
                writer.WriteString("method", operation.Method);
                writer.WriteString("path", operation.Path);
                writer.WriteStartArray("pathParameters");
                foreach (var parameter in operation.PathParameters) {
                    writer.WriteStartObject();
                    writer.WriteString("name", parameter.Name);
                    writer.WriteString("type", parameter.Type);
                    WriteManifestConstraints(writer, parameter.Constraints);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                if (operation.Request is not null)
                    writer.WriteString("request", operation.Request);
                if (operation.Response is not null)
                    writer.WriteString("response", operation.Response);
                writer.WriteNumber("successStatus", operation.SuccessStatus);
                writer.WriteStartArray("failureCodes");
                foreach (var failureCode in operation.FailureCodes)
                    writer.WriteStringValue(failureCode);
                writer.WriteEndArray();
                WriteFailures(writer, operation.Failures);
                writer.WriteStartObject("errors");
                foreach (var status in ErrorStatuses)
                    writer.WriteString(status, problemName);
                foreach (var extraStatus in operation.Failures
                             .Select(failure => failure.Status)
                             .Where(status => status is not null
                                 && !ErrorStatuses.Contains(status.Value.ToString(CultureInfo.InvariantCulture)))
                             .Select(status => status!.Value.ToString(CultureInfo.InvariantCulture))
                             .Distinct(StringComparer.Ordinal)
                             .OrderBy(status => status, StringComparer.Ordinal))
                    writer.WriteString(extraStatus, problemName);
                writer.WriteEndObject();
                if (operation.NotFoundNullCode is not null)
                    writer.WriteString("notFoundNull", operation.NotFoundNullCode);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            if (messages.HasContent)
                WriteMessages(writer, "messages", messages);
            if (hubs.Count > 0) {
                writer.WriteStartArray("hubs");
                foreach (var hub in hubs) {
                    writer.WriteStartObject();
                    writer.WriteString("name", hub.Name);
                    writer.WriteString("domain", hub.Domain);
                    writer.WriteString("path", hub.Path);
                    WriteHubAuth(writer, hub.RequiresAuthentication, hub.Policies, hub.FailureCodes,
                        hub.UnauthenticatedCode, hub.ForbiddenCode);
                    writer.WriteStartArray("methods");
                    foreach (var method in hub.Methods) {
                        writer.WriteStartObject();
                        writer.WriteString("name", method.Name);
                        writer.WriteString("kind", method.Kind);
                        writer.WriteStartArray("parameters");
                        foreach (var parameter in method.Parameters) {
                            writer.WriteStartObject();
                            writer.WriteString("name", parameter.Name);
                            writer.WriteString("type", parameter.Type);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndArray();
                        if (method.Response is not null)
                            writer.WriteString("response", method.Response);
                        WriteHubAuth(writer, null, method.Policies, method.FailureCodes,
                            method.UnauthenticatedCode, method.ForbiddenCode);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.WriteStartArray("messages");
                    foreach (var message in hub.Messages) {
                        writer.WriteStartObject();
                        writer.WriteString("name", message.Name);
                        writer.WriteStartArray("payload");
                        foreach (var field in message.Payload) {
                            writer.WriteStartObject();
                            writer.WriteString("name", field.Name);
                            writer.WriteString("type", field.Type);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndArray();
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return FinishJson(stream);
    }

    private static void WriteHubAuth(
        Utf8JsonWriter writer,
        bool? requiresAuthentication,
        IReadOnlyList<string> policies,
        IReadOnlyList<string> failureCodes,
        string? unauthenticatedCode,
        string? forbiddenCode) {
        if (requiresAuthentication is false && policies.Count == 0 && failureCodes.Count == 0
            && unauthenticatedCode is null && forbiddenCode is null)
            return;
        if (requiresAuthentication is { } required)
            writer.WriteBoolean("requiresAuthentication", required);
        if (policies.Count > 0) {
            writer.WriteStartArray("policies");
            foreach (var policy in policies)
                writer.WriteStringValue(policy);
            writer.WriteEndArray();
        }
        if (failureCodes.Count > 0) {
            writer.WriteStartArray("failureCodes");
            foreach (var code in failureCodes)
                writer.WriteStringValue(code);
            writer.WriteEndArray();
        }
        if (unauthenticatedCode is not null)
            writer.WriteString("unauthenticatedCode", unauthenticatedCode);
        if (forbiddenCode is not null)
            writer.WriteString("forbiddenCode", forbiddenCode);
    }

    private static void WriteHubs(Utf8JsonWriter writer, IReadOnlyList<ResolvedHub> hubs) {
        writer.WriteStartArray("x-poly-hubs");
        foreach (var hub in hubs) {
            writer.WriteStartObject();
            writer.WriteString("name", hub.Name);
            writer.WriteString("domain", hub.Domain);
            writer.WriteString("path", hub.Path);
            WriteHubAuth(writer, hub.RequiresAuthentication, hub.Policies, hub.FailureCodes,
                hub.UnauthenticatedCode, hub.ForbiddenCode);
            writer.WriteStartArray("methods");
            foreach (var method in hub.Methods) {
                writer.WriteStartObject();
                writer.WriteString("name", method.Name);
                writer.WriteString("kind", method.Kind);
                writer.WriteStartArray("parameters");
                foreach (var parameter in method.Parameters) {
                    writer.WriteStartObject();
                    writer.WriteString("name", parameter.Name);
                    writer.WriteString("type", parameter.Type);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                if (method.Response is not null)
                    writer.WriteString("response", method.Response);
                WriteHubAuth(writer, null, method.Policies, method.FailureCodes,
                    method.UnauthenticatedCode, method.ForbiddenCode);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("messages");
            foreach (var message in hub.Messages) {
                writer.WriteStartObject();
                writer.WriteString("name", message.Name);
                writer.WriteStartArray("payload");
                foreach (var field in message.Payload) {
                    writer.WriteStartObject();
                    writer.WriteString("name", field.Name);
                    writer.WriteString("type", field.Type);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static string WriteOpenApiJson(
        IReadOnlyList<HttpContractType> types,
        IReadOnlyList<ResolvedOperation> operations,
        IReadOnlyList<ResolvedHub> hubs,
        string problemName,
        HttpContractMessages messages) {
        var schemaNames = types.Select(type => type.Name).ToHashSet(StringComparer.Ordinal);
        var paths = new Dictionary<string, List<ResolvedOperation>>(StringComparer.Ordinal);
        foreach (var operation in operations) {
            if (!paths.TryGetValue(operation.Path, out var list)) {
                list = [];
                paths[operation.Path] = list;
            }
            list.Add(operation);
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonOptions())) {
            writer.WriteStartObject();
            writer.WriteString("openapi", "3.1.0");
            writer.WriteStartObject("info");
            writer.WriteString("title", "Poly Generated API");
            writer.WriteString("version", "1.0.0");
            writer.WriteEndObject();
            writer.WriteStartObject("paths");
            foreach (var (path, pathOperations) in paths) {
                writer.WriteStartObject(path);
                foreach (var operation in pathOperations) {
                    writer.WriteStartObject(operation.Method.ToLowerInvariant());
                    writer.WriteString("operationId", operation.OperationId);
                    writer.WriteString("x-poly-domain", operation.Domain);
                    writer.WriteStartArray("x-poly-failure-codes");
                    foreach (var failureCode in operation.FailureCodes)
                        writer.WriteStringValue(failureCode);
                    writer.WriteEndArray();
                    writer.WriteStartArray("x-poly-failures");
                    foreach (var failure in operation.Failures) {
                        writer.WriteStartObject();
                        writer.WriteString("code", failure.Code);
                        if (failure.Status is { } failureStatus)
                            writer.WriteNumber("status", failureStatus);
                        if (failure.Alias is { } failureAlias)
                            writer.WriteString("alias", failureAlias);
                        if (failure.Message is { } failureMessage)
                            writer.WriteString("message", failureMessage);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    if (operation.NotFoundNullCode is { } notFoundNull)
                        writer.WriteString("x-poly-notFoundNull", notFoundNull);
                    writer.WriteStartArray("tags");
                    writer.WriteStringValue("poly");
                    writer.WriteEndArray();
                    if (operation.PathParameters.Count > 0) {
                        writer.WriteStartArray("parameters");
                        foreach (var parameter in operation.PathParameters) {
                            writer.WriteStartObject();
                            writer.WriteString("name", parameter.Name);
                            writer.WriteString("in", "path");
                            writer.WriteBoolean("required", true);
                            writer.WritePropertyName("schema");
                            WriteSchema(writer, parameter.Type, schemaNames, parameter.Constraints);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndArray();
                    }
                    if (operation.Request is not null) {
                        writer.WriteStartObject("requestBody");
                        writer.WriteBoolean("required", true);
                        writer.WriteStartObject("content");
                        writer.WriteStartObject("application/json");
                        writer.WritePropertyName("schema");
                        WriteSchema(writer, operation.Request, schemaNames);
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }
                    writer.WriteStartObject("responses");
                    writer.WriteStartObject(operation.SuccessStatus.ToString(CultureInfo.InvariantCulture));
                    writer.WriteString("description", "Success");
                    if (operation.Response is not null) {
                        writer.WriteStartObject("content");
                        writer.WriteStartObject("application/json");
                        writer.WritePropertyName("schema");
                        WriteSchema(writer, operation.Response, schemaNames);
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }
                    writer.WriteEndObject();
                    foreach (var status in ErrorStatuses) {
                        writer.WriteStartObject(status);
                        writer.WriteString("description", ErrorDescriptions[status]);
                        writer.WriteStartObject("content");
                        writer.WriteStartObject("application/problem+json");
                        writer.WriteStartObject("schema");
                        writer.WriteString("$ref", $"#/components/schemas/{problemName}");
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }
                    foreach (var extraStatus in operation.Failures
                                 .Where(failure => failure.Status is { } failureStatus
                                     && !ErrorStatuses.Contains(failureStatus.ToString(CultureInfo.InvariantCulture)))
                                 .Select(failure => failure.Status!.Value.ToString(CultureInfo.InvariantCulture))
                                 .Distinct(StringComparer.Ordinal)
                                 .OrderBy(status => status, StringComparer.Ordinal)) {
                        writer.WriteStartObject(extraStatus);
                        writer.WriteString("description", "Error");
                        writer.WriteStartObject("content");
                        writer.WriteStartObject("application/problem+json");
                        writer.WriteStartObject("schema");
                        writer.WriteString("$ref", $"#/components/schemas/{problemName}");
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            if (hubs.Count > 0)
                WriteHubs(writer, hubs);
            if (messages.HasContent)
                WriteMessages(writer, "x-poly-messages", messages);
            writer.WriteStartObject("components");
            writer.WriteStartObject("schemas");
            foreach (var type in types) {
                writer.WriteStartObject(type.Name);
                if (type.Kind == HttpContractTypeKind.Enum) {
                    writer.WriteString("type", "string");
                    writer.WriteStartArray("enum");
                    foreach (var member in type.Members)
                        writer.WriteStringValue(member);
                    writer.WriteEndArray();
                }
                else {
                    writer.WriteString("type", "object");
                    writer.WriteStartObject("properties");
                    foreach (var property in type.Properties) {
                        writer.WritePropertyName(property.Name);
                        WritePropertySchema(writer, property, schemaNames);
                    }
                    writer.WriteEndObject();
                    var required = type.Properties
                        .Where(property => !IsNullable(property.Type))
                        .Select(property => property.Name)
                        .ToList();
                    if (required.Count > 0) {
                        writer.WriteStartArray("required");
                        foreach (var name in required)
                            writer.WriteStringValue(name);
                        writer.WriteEndArray();
                    }
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return FinishJson(stream);
    }

    private static void WriteFailures(Utf8JsonWriter writer, IReadOnlyList<HttpContractFailure> failures) {
        writer.WriteStartArray("failures");
        foreach (var failure in failures) {
            writer.WriteStartObject();
            writer.WriteString("code", failure.Code);
            if (failure.Status is { } status)
                writer.WriteNumber("status", status);
            if (failure.Alias is { } alias)
                writer.WriteString("alias", alias);
            if (failure.Message is { } message)
                writer.WriteString("message", message);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void WriteMessages(Utf8JsonWriter writer, string propertyName, HttpContractMessages messages) {
        writer.WriteStartObject(propertyName);
        writer.WriteStartArray("authored");
        foreach (var message in messages.Authored) {
            writer.WriteStartObject();
            writer.WriteString("code", message.Code);
            if (message.Key is { } key)
                writer.WriteString("key", key);
            writer.WriteString("template", message.Template);
            writer.WriteStartArray("placeholders");
            foreach (var placeholder in message.Placeholders)
                writer.WriteStringValue(placeholder);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteStartArray("locales");
        foreach (var locale in messages.DefaultLocales)
            writer.WriteStringValue(locale);
        writer.WriteEndArray();
        WriteMessageTable(writer, "templates", messages.Templates);
        WriteMessageTable(writer, "titles", messages.Titles);
        writer.WriteEndObject();
    }

    private static void WriteMessageTable(
        Utf8JsonWriter writer,
        string propertyName,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> table) {
        writer.WriteStartObject(propertyName);
        foreach (var culture in table.Keys.OrderBy(static key => key, StringComparer.Ordinal)) {
            writer.WriteStartObject(culture);
            foreach (var entry in table[culture].OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                writer.WriteString(entry.Key, entry.Value);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    private static HttpContractMessages MergeMessages(IEnumerable<HttpContractMessages> sources) {
        var authored = new List<HttpContractMessage>();
        var codes = new HashSet<string>(StringComparer.Ordinal);
        var locales = new List<string>();
        var templates = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
        var titles = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var source in sources) {
            foreach (var message in source.Authored) {
                if (codes.Add(message.Code))
                    authored.Add(message);
            }
            foreach (var locale in source.DefaultLocales) {
                if (!locales.Contains(locale, StringComparer.Ordinal))
                    locales.Add(locale);
            }
            MergeTable(source.Templates, templates);
            MergeTable(source.Titles, titles);
        }
        return new HttpContractMessages(
            [.. authored.OrderBy(static message => message.Code, StringComparer.Ordinal)],
            locales,
            templates.ToDictionary(
                static pair => pair.Key,
                static pair => (IReadOnlyDictionary<string, string>)pair.Value,
                StringComparer.Ordinal),
            titles.ToDictionary(
                static pair => pair.Key,
                static pair => (IReadOnlyDictionary<string, string>)pair.Value,
                StringComparer.Ordinal));
    }

    private static void MergeTable(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> source,
        SortedDictionary<string, SortedDictionary<string, string>> target) {
        foreach (var (culture, entries) in source) {
            if (!target.TryGetValue(culture, out var aggregate))
                target[culture] = aggregate = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, template) in entries)
                aggregate.TryAdd(key, template);
        }
    }

    private static void WriteManifestConstraints(Utf8JsonWriter writer, HttpContractConstraints? constraints) {
        if (constraints is null || constraints.IsEmpty)
            return;
        writer.WriteStartObject("constraints");
        WriteConstraintFields(writer, constraints);
        writer.WriteEndObject();
    }

    private static void WriteConstraintFields(Utf8JsonWriter writer, HttpContractConstraints constraints) {
        if (constraints.MinLength is { } minLength)
            writer.WriteNumber("minLength", minLength);
        if (constraints.MaxLength is { } maxLength)
            writer.WriteNumber("maxLength", maxLength);
        if (constraints.Minimum is { } minimum) {
            writer.WritePropertyName("minimum");
            minimum.WriteTo(writer);
        }
        if (constraints.Maximum is { } maximum) {
            writer.WritePropertyName("maximum");
            maximum.WriteTo(writer);
        }
        if (constraints.Pattern is { } pattern)
            writer.WriteString("pattern", pattern);
    }

    private static void WritePropertySchema(Utf8JsonWriter writer, HttpContractProperty property, IReadOnlySet<string> schemaNames) {
        writer.WriteStartObject();
        WriteSchemaBody(writer, property.Type, schemaNames, property.Constraints, property.Default);
        writer.WriteEndObject();
    }

    private static void WriteSchema(
        Utf8JsonWriter writer,
        string type,
        IReadOnlySet<string> schemaNames,
        HttpContractConstraints? constraints = null) {
        writer.WriteStartObject();
        WriteSchemaBody(writer, type, schemaNames, constraints, null);
        writer.WriteEndObject();
    }

    private static void WriteSchemaBody(
        Utf8JsonWriter writer,
        string type,
        IReadOnlySet<string> schemaNames,
        HttpContractConstraints? constraints,
        JsonElement? defaultValue) {
        var nullable = IsNullable(type);
        var core = nullable ? type[..^1] : type;
        if (schemaNames.Contains(core)) {
            if (nullable) {
                writer.WriteStartArray("anyOf");
                writer.WriteStartObject();
                writer.WriteString("$ref", $"#/components/schemas/{core}");
                writer.WriteEndObject();
                writer.WriteStartObject();
                writer.WriteString("type", "null");
                writer.WriteEndObject();
                writer.WriteEndArray();
            }
            else {
                writer.WriteString("$ref", $"#/components/schemas/{core}");
            }
        }
        else if (string.Equals(core, "byte[]", StringComparison.Ordinal)) {
            WriteSchemaType(writer, "string", nullable);
            writer.WriteString("contentEncoding", "base64");
        }
        else if (core.EndsWith("[]", StringComparison.Ordinal)) {
            WriteArraySchemaBody(writer, core[..^2], schemaNames, nullable);
        }
        else if (core.StartsWith("IReadOnlyList<", StringComparison.Ordinal) && core.EndsWith('>')) {
            WriteArraySchemaBody(writer, core["IReadOnlyList<".Length..^1], schemaNames, nullable);
        }
        else if (core.StartsWith("IReadOnlyDictionary<", StringComparison.Ordinal) && core.EndsWith('>')) {
            WriteSchemaType(writer, "object", nullable);
            writer.WriteBoolean("additionalProperties", true);
        }
        else {
            switch (core) {
                case "bool":
                    WriteSchemaType(writer, "boolean", nullable);
                    break;
                case "int" or "short" or "byte" or "sbyte" or "uint" or "ushort":
                    WriteSchemaType(writer, "integer", nullable);
                    writer.WriteString("format", "int32");
                    break;
                case "long" or "ulong":
                    WriteSchemaType(writer, "integer", nullable);
                    writer.WriteString("format", "int64");
                    break;
                case "decimal" or "double" or "float":
                    WriteSchemaType(writer, "number", nullable);
                    break;
                case "DateTime":
                    WriteSchemaType(writer, "string", nullable);
                    writer.WriteString("format", "date-time");
                    break;
                case "DateOnly":
                    WriteSchemaType(writer, "string", nullable);
                    writer.WriteString("format", "date");
                    break;
                case "TimeOnly":
                    WriteSchemaType(writer, "string", nullable);
                    writer.WriteString("format", "time");
                    break;
                case "Guid":
                    WriteSchemaType(writer, "string", nullable);
                    writer.WriteString("format", "uuid");
                    break;
                default:
                    WriteSchemaType(writer, "string", nullable);
                    break;
            }
        }
        if (constraints is not null && !constraints.IsEmpty)
            WriteConstraintFields(writer, constraints);
        if (defaultValue is { } value) {
            writer.WritePropertyName("default");
            value.WriteTo(writer);
        }
    }

    private static void WriteSchemaType(Utf8JsonWriter writer, string type, bool nullable) {
        if (nullable) {
            writer.WriteStartArray("type");
            writer.WriteStringValue(type);
            writer.WriteStringValue("null");
            writer.WriteEndArray();
        }
        else {
            writer.WriteString("type", type);
        }
    }

    private static void WriteArraySchemaBody(
        Utf8JsonWriter writer,
        string itemType,
        IReadOnlySet<string> schemaNames,
        bool nullable) {
        WriteSchemaType(writer, "array", nullable);
        writer.WritePropertyName("items");
        WriteSchema(writer, itemType, schemaNames);
    }

    private static string FinishJson(MemoryStream stream) {
        var text = Encoding.UTF8.GetString(stream.ToArray()).Replace("\r\n", "\n", StringComparison.Ordinal);
        return text.EndsWith('\n') ? text : text + "\n";
    }

    private static JsonWriterOptions JsonOptions() => new() {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static bool IsNullable(string type) => type.EndsWith('?');

    private static bool IsListType(string type) =>
        type.EndsWith("[]", StringComparison.Ordinal)
        || (type.StartsWith("IReadOnlyList<", StringComparison.Ordinal) && type.EndsWith('>'));

    private static bool IsValueType(string type, IReadOnlySet<string> enumNames) {
        if (IsListType(type))
            return false;
        return ValueTypeKeywords.Contains(type) || enumNames.Contains(type);
    }

    private static readonly IReadOnlyDictionary<string, string> FrameworkTypeNames =
        new Dictionary<string, string>(StringComparer.Ordinal) {
            ["IReadOnlyList"] = "global::System.Collections.Generic.IReadOnlyList",
            ["IReadOnlyDictionary"] = "global::System.Collections.Generic.IReadOnlyDictionary",
            ["IEnumerable"] = "global::System.Collections.Generic.IEnumerable",
            ["ICollection"] = "global::System.Collections.Generic.ICollection",
            ["List"] = "global::System.Collections.Generic.List",
            ["DateTime"] = "global::System.DateTime",
            ["DateTimeOffset"] = "global::System.DateTimeOffset",
            ["DateOnly"] = "global::System.DateOnly",
            ["TimeOnly"] = "global::System.TimeOnly",
            ["TimeSpan"] = "global::System.TimeSpan",
            ["Guid"] = "global::System.Guid",
        };

    private static string CSharpType(string type, IReadOnlySet<string> declaredTypes) =>
        TypeIdentifierPattern.Replace(type, match =>
            !declaredTypes.Contains(match.Value) && FrameworkTypeNames.TryGetValue(match.Value, out var qualified)
                ? qualified
                : match.Value);

    private static string PascalCase(string name) =>
        string.IsNullOrEmpty(name) ? name : char.ToUpperInvariant(name[0]) + name[1..];

    private static string EscapeIdentifier(string name) =>
        Keywords.Contains(name) ? "@" + name : name;

    private static string EscapeStringLiteral(string text) {
        var builder = new StringBuilder(text.Length + 8);
        foreach (var character in text) {
            switch (character) {
                case '\\': builder.Append("\\\\"); break;
                case '"': builder.Append("\\\""); break;
                case '\r': builder.Append("\\r"); break;
                case '\n': builder.Append("\\n"); break;
                case '\t': builder.Append("\\t"); break;
                default: builder.Append(character); break;
            }
        }
        return builder.ToString();
    }

    private const string ProjectSource = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net11.0</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>disable</ImplicitUsings>
            <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
            <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
          </PropertyGroup>
        </Project>

        """;

    private static string WriteContractsSource(
        IReadOnlyList<HttpContractType> types,
        IReadOnlySet<string> typeNames,
        IReadOnlySet<string> enumNames,
        string problemName,
        bool hasMessages) {
        var builder = new StringBuilder();
        builder.Append("// <auto-generated/>\n");
        builder.Append("#nullable enable\n\n");
        builder.Append("namespace ").Append(ClientNamespace).Append(";\n\n");
        foreach (var type in types) {
            if (type.Kind == HttpContractTypeKind.Enum) {
                builder.Append("public enum ").Append(type.Name).Append('\n');
                builder.Append("{\n");
                foreach (var member in type.Members)
                    builder.Append("    ").Append(EscapeIdentifier(member)).Append(",\n");
                builder.Append("}\n\n");
                continue;
            }
            builder.Append("public sealed record ").Append(type.Name).Append('\n');
            builder.Append("{\n");
            foreach (var property in type.Properties) {
                var csharpName = EscapeIdentifier(PascalCase(property.Name));
                builder.Append("    public ").Append(CSharpType(property.Type, typeNames)).Append(' ').Append(csharpName).Append(" { get; init; }");
                var initializer = PropertyInitializer(property, enumNames);
                if (initializer is not null)
                    builder.Append(" = ").Append(initializer).Append(';');
                builder.Append('\n');
            }
            builder.Append("}\n\n");
        }
        builder.Append("public sealed class PolyApiException : global::System.Exception\n");
        builder.Append("{\n");
        builder.Append("    public int StatusCode { get; }\n");
        builder.Append("    public string? Code { get; }\n");
        builder.Append("    public string? Alias { get; }\n");
        builder.Append("    public string? MessageKey { get; }\n");
        builder.Append("    public global::System.Collections.Generic.IReadOnlyDictionary<string, object?>? Arguments { get; }\n");
        builder.Append("    public ").Append(problemName).Append("? Problem { get; }\n\n");
        builder.Append("    public PolyApiException(int statusCode, ").Append(problemName).Append("? problem)\n");
        builder.Append("        : base(problem?.Detail is { Length: > 0 } detail ? detail : $\"Request failed with status {statusCode}.\")\n");
        builder.Append("    {\n");
        builder.Append("        StatusCode = statusCode;\n");
        builder.Append("        Code = problem?.Code;\n");
        builder.Append("        Alias = problem?.Alias;\n");
        builder.Append("        MessageKey = problem?.MessageKey;\n");
        builder.Append("        Arguments = problem?.Arguments;\n");
        builder.Append("        Problem = problem;\n");
        builder.Append("    }\n");
        if (hasMessages) {
            builder.Append("\n");
            builder.Append("    public string Localize(global::System.Globalization.CultureInfo culture)\n");
            builder.Append("    {\n");
            builder.Append("        global::System.ArgumentNullException.ThrowIfNull(culture);\n");
            builder.Append("        string? template = null;\n");
            builder.Append("        if (MessageKey is not null)\n");
            builder.Append("            template = PolyApiMessages.Template(MessageKey, culture.Name);\n");
            builder.Append("        if (template is null && Code is not null)\n");
            builder.Append("            template = PolyApiMessages.Template(Code, culture.Name);\n");
            builder.Append("        if (template is not null)\n");
            builder.Append("        {\n");
            builder.Append("            var formatted = PolyApiMessages.Format(template, Arguments, culture);\n");
            builder.Append("            if (formatted is not null)\n");
            builder.Append("                return formatted;\n");
            builder.Append("        }\n");
            builder.Append("        return Problem?.Detail ?? Message;\n");
            builder.Append("    }\n");
        }
        builder.Append("}\n");
        return builder.ToString();
    }

    private static string? PropertyInitializer(HttpContractProperty property, IReadOnlySet<string> enumNames) {
        if (property.Default is { } defaultValue && IsNullable(property.Type))
            return CSharpDefault(defaultValue, property.Type, enumNames);
        if (IsNullable(property.Type))
            return null;
        if (IsListType(property.Type))
            return "[]";
        if (IsValueType(property.Type, enumNames))
            return null;
        return "default!";
    }

    private static string CSharpDefault(JsonElement value, string propertyType, IReadOnlySet<string> enumNames) {
        var underlying = IsNullable(propertyType) ? propertyType[..^1] : propertyType;
        switch (value.ValueKind) {
            case JsonValueKind.String: {
                    var text = value.GetString() ?? "";
                    if (enumNames.Contains(underlying))
                        return "global::" + ClientNamespace + "." + underlying + "." + EscapeIdentifier(text);
                    if (underlying == "char" && text.Length == 1)
                        return "'" + EscapeCharLiteral(text[0]) + "'";
                    return "\"" + EscapeStringLiteral(text) + "\"";
                }
            case JsonValueKind.True:
                return "true";
            case JsonValueKind.False:
                return "false";
            case JsonValueKind.Number: {
                    var raw = value.GetRawText();
                    return underlying switch {
                        "decimal" => raw + "m",
                        "float" => raw + "f",
                        "ulong" => raw + "UL",
                        "uint" => raw + "U",
                        _ => raw,
                    };
                }
            default:
                return "default!";
        }
    }

    private static string EscapeCharLiteral(char character) => character switch {
        '\\' => "\\\\",
        '\'' => "\\'",
        '\r' => "\\r",
        '\n' => "\\n",
        '\t' => "\\t",
        _ => character.ToString(),
    };

    private static string WriteClientSource(
        IReadOnlyList<ResolvedOperation> operations,
        IReadOnlyList<ResolvedHub> hubs,
        IReadOnlySet<string> typeNames,
        IReadOnlySet<string> enumNames,
        string problemName,
        HttpContractMessages messages) {
        var builder = new StringBuilder();
        string? supportSource = null;
        IReadOnlyList<string> supportUsings = [];
        if (messages.HasContent)
            (supportSource, supportUsings) = FailureMessageSupportSource();
        builder.Append("// <auto-generated/>\n");
        builder.Append("#nullable enable\n\n");
        foreach (var usingNamespace in supportUsings)
            builder.Append("using ").Append(usingNamespace).Append(";\n");
        if (supportUsings.Count > 0)
            builder.Append('\n');
        builder.Append("namespace ").Append(ClientNamespace).Append(";\n\n");
        builder.Append("public sealed class PolyApiClient\n");
        builder.Append("{\n");
        builder.Append("    private readonly global::System.Net.Http.HttpClient _http;\n");
        builder.Append("    private static readonly global::System.Text.Json.JsonSerializerOptions JsonOptions =\n");
        builder.Append("        new(global::System.Text.Json.JsonSerializerDefaults.Web)\n");
        builder.Append("        {\n");
        builder.Append("            Converters = { new global::System.Text.Json.Serialization.JsonStringEnumConverter() },\n");
        builder.Append("        };\n\n");
        builder.Append("    public PolyApiClient(global::System.Net.Http.HttpClient http)\n");
        builder.Append("    {\n");
        builder.Append("        global::System.ArgumentNullException.ThrowIfNull(http);\n");
        builder.Append("        _http = http;\n");
        builder.Append("    }\n\n");
        builder.Append("    private static string EscapePath(object value) => global::System.Uri.EscapeDataString(\n");
        builder.Append("        global::System.Convert.ToString(value, global::System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);\n");

        foreach (var operation in operations)
            WriteClientMethod(builder, operation, typeNames, enumNames, problemName);

        builder.Append("\n    private static async global::System.Threading.Tasks.Task<").Append(problemName).Append("?> ReadProblemAsync(\n");
        builder.Append("        global::System.Net.Http.HttpResponseMessage response, global::System.Threading.CancellationToken cancellationToken)\n");
        builder.Append("    {\n");
        builder.Append("        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);\n");
        builder.Append("        if (string.IsNullOrWhiteSpace(body))\n");
        builder.Append("            return null;\n");
        builder.Append("        try\n");
        builder.Append("        {\n");
        builder.Append("            return global::System.Text.Json.JsonSerializer.Deserialize<").Append(problemName).Append(">(body, JsonOptions);\n");
        builder.Append("        }\n");
        builder.Append("        catch (global::System.Text.Json.JsonException)\n");
        builder.Append("        {\n");
        builder.Append("            return null;\n");
        builder.Append("        }\n");
        builder.Append("    }\n");
        builder.Append("}\n");
        if (hubs.Count > 0)
            WriteHubClients(builder, hubs, typeNames);
        if (messages.HasContent) {
            builder.Append('\n').Append(supportSource).Append('\n');
            WritePolyApiMessages(builder, messages);
        }
        return builder.ToString();
    }

    private static (string Body, IReadOnlyList<string> Usings) FailureMessageSupportSource() {
        var types = RuntimeSupport.Types
            .Where(static type => type.Name is "FailureMessageArgument" or "FailureMessageFormat")
            .ToArray();
        var unit = new CSharpWriter(static name => name, ClientNamespace)
            .Write(new CompilationUnitNode([], ClientNamespace, types, null));
        var lines = unit.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var usings = new List<string>();
        var namespaceIndex = -1;
        for (var i = 0; i < lines.Length; i++) {
            var line = lines[i];
            if (line.StartsWith("using ", StringComparison.Ordinal) && line.EndsWith(';')) {
                var name = line["using ".Length..^1];
                if (!string.Equals(name, "Poly.Runtime", StringComparison.Ordinal))
                    usings.Add(name);
            }
            if (line.StartsWith("namespace ", StringComparison.Ordinal)) {
                namespaceIndex = i;
                break;
            }
        }
        if (namespaceIndex < 0)
            throw new InvalidOperationException("The failure message formatter did not print a namespace.");
        var body = string.Join("\n", lines[(namespaceIndex + 1)..]).Trim();
        return (body, usings);
    }

    private static void WritePolyApiMessages(StringBuilder builder, HttpContractMessages messages) {
        var authored = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages.Authored)
            authored.TryAdd(message.Code, message.Template);
        var templates = messages.Templates;
        var titles = messages.Titles;
        var localeTemplates = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var locale in messages.DefaultLocales) {
            if (templates.TryGetValue(locale, out var entries))
                foreach (var (key, template) in entries)
                    localeTemplates.TryAdd(key, template);
        }
        var localeTitles = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var locale in messages.DefaultLocales) {
            if (titles.TryGetValue(locale, out var entries))
                foreach (var (key, template) in entries)
                    localeTitles.TryAdd(key, template);
        }

        builder.Append("public static class PolyApiMessages\n{\n");
        builder.Append("    public static string? Template(string keyOrCode, string culture)\n");
        builder.Append("    {\n");
        builder.Append("        global::System.ArgumentNullException.ThrowIfNull(keyOrCode);\n");
        builder.Append("        global::System.ArgumentNullException.ThrowIfNull(culture);\n");
        builder.Append("        var template = ResolveTemplate(keyOrCode, culture);\n");
        builder.Append("        if (template is not null)\n");
        builder.Append("            return template;\n");
        builder.Append("        return AuthoredTemplate(keyOrCode);\n");
        builder.Append("    }\n\n");
        builder.Append("    public static string? Title(string kind, string culture)\n");
        builder.Append("    {\n");
        builder.Append("        global::System.ArgumentNullException.ThrowIfNull(kind);\n");
        builder.Append("        global::System.ArgumentNullException.ThrowIfNull(culture);\n");
        builder.Append("        return ResolveTitle(kind, culture);\n");
        builder.Append("    }\n\n");
        AppendResolveMethod(builder, "ResolveTemplate", "key", "FindTemplate", "FindLocaleTemplate");
        AppendResolveMethod(builder, "ResolveTitle", "kind", "FindTitle", "FindLocaleTitle");
        AppendCultureSwitch(builder, "FindTemplate", "key", templates);
        AppendCultureSwitch(builder, "FindTitle", "kind", titles);
        AppendKeySwitch(builder, "FindLocaleTemplate", "key", localeTemplates);
        AppendKeySwitch(builder, "FindLocaleTitle", "kind", localeTitles);
        AppendKeySwitch(builder, "AuthoredTemplate", "code", authored);
        builder.Append("    internal static string? Format(\n");
        builder.Append("        string template,\n");
        builder.Append("        global::System.Collections.Generic.IReadOnlyDictionary<string, object?>? arguments,\n");
        builder.Append("        global::System.IFormatProvider provider)\n");
        builder.Append("    {\n");
        builder.Append("        if (arguments is null)\n");
        builder.Append("            return global::").Append(ClientNamespace).Append(".FailureMessageFormat.Format(template, null, provider);\n");
        builder.Append("        var converted = new global::").Append(ClientNamespace).Append(".FailureMessageArgument[arguments.Count];\n");
        builder.Append("        var index = 0;\n");
        builder.Append("        foreach (var pair in arguments)\n");
        builder.Append("        {\n");
        builder.Append("            converted[index] = new global::").Append(ClientNamespace).Append(".FailureMessageArgument(pair.Key, ConvertArgument(pair.Value));\n");
        builder.Append("            index++;\n");
        builder.Append("        }\n");
        builder.Append("        return global::").Append(ClientNamespace).Append(".FailureMessageFormat.Format(template, converted, provider);\n");
        builder.Append("    }\n\n");
        builder.Append("    private static object? ConvertArgument(object? value)\n");
        builder.Append("    {\n");
        builder.Append("        if (value is null)\n");
        builder.Append("            return null;\n");
        builder.Append("        if (value is global::System.Text.Json.JsonElement element)\n");
        builder.Append("        {\n");
        builder.Append("            switch (element.ValueKind)\n");
        builder.Append("            {\n");
        builder.Append("                case global::System.Text.Json.JsonValueKind.Null:\n");
        builder.Append("                case global::System.Text.Json.JsonValueKind.Undefined:\n");
        builder.Append("                    return null;\n");
        builder.Append("                case global::System.Text.Json.JsonValueKind.String:\n");
        builder.Append("                    return element.GetString();\n");
        builder.Append("                case global::System.Text.Json.JsonValueKind.True:\n");
        builder.Append("                    return true;\n");
        builder.Append("                case global::System.Text.Json.JsonValueKind.False:\n");
        builder.Append("                    return false;\n");
        builder.Append("                case global::System.Text.Json.JsonValueKind.Number:\n");
        builder.Append("                    return element.TryGetDecimal(out var number) ? number : element.GetRawText();\n");
        builder.Append("                default:\n");
        builder.Append("                    return element.GetRawText();\n");
        builder.Append("            }\n");
        builder.Append("        }\n");
        builder.Append("        if (value is decimal or string or bool)\n");
        builder.Append("            return value;\n");
        builder.Append("        return global::System.Convert.ToString(value, global::System.Globalization.CultureInfo.InvariantCulture);\n");
        builder.Append("    }\n");
        builder.Append("}\n");
    }

    private static void AppendResolveMethod(
        StringBuilder builder,
        string name,
        string keyParameter,
        string findMethod,
        string findLocaleMethod) {
        builder.Append("    internal static string? ").Append(name).Append("(string ").Append(keyParameter).Append(", string culture)\n");
        builder.Append("    {\n");
        builder.Append("        var current = culture;\n");
        builder.Append("        while (true)\n");
        builder.Append("        {\n");
        builder.Append("            var found = ").Append(findMethod).Append('(').Append(keyParameter).Append(", current);\n");
        builder.Append("            if (found is not null)\n");
        builder.Append("                return found;\n");
        builder.Append("            var dash = current.LastIndexOf('-');\n");
        builder.Append("            if (dash < 0)\n");
        builder.Append("                break;\n");
        builder.Append("            current = current.Substring(0, dash);\n");
        builder.Append("        }\n");
        builder.Append("        return ").Append(findLocaleMethod).Append('(').Append(keyParameter).Append(");\n");
        builder.Append("    }\n\n");
    }

    private static void AppendCultureSwitch(
        StringBuilder builder,
        string name,
        string keyParameter,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> table) {
        builder.Append("    private static string? ").Append(name).Append("(string ").Append(keyParameter).Append(", string culture) => culture switch\n");
        builder.Append("    {\n");
        foreach (var culture in table.Keys.OrderBy(static key => key, StringComparer.Ordinal)) {
            builder.Append("        \"").Append(EscapeStringLiteral(culture)).Append("\" => ").Append(keyParameter).Append(" switch\n");
            builder.Append("        {\n");
            foreach (var entry in table[culture].OrderBy(static pair => pair.Key, StringComparer.Ordinal)) {
                builder.Append("            \"").Append(EscapeStringLiteral(entry.Key)).Append("\" => \"")
                    .Append(EscapeStringLiteral(entry.Value)).Append("\",\n");
            }
            builder.Append("            _ => null,\n");
            builder.Append("        },\n");
        }
        builder.Append("        _ => null,\n");
        builder.Append("    };\n\n");
    }

    private static void AppendKeySwitch(
        StringBuilder builder,
        string name,
        string keyParameter,
        IReadOnlyDictionary<string, string> entries) {
        builder.Append("    private static string? ").Append(name).Append("(string ").Append(keyParameter).Append(") => ")
            .Append(keyParameter).Append(" switch\n");
        builder.Append("    {\n");
        foreach (var entry in entries.OrderBy(static pair => pair.Key, StringComparer.Ordinal)) {
            builder.Append("        \"").Append(EscapeStringLiteral(entry.Key)).Append("\" => \"")
                .Append(EscapeStringLiteral(entry.Value)).Append("\",\n");
        }
        builder.Append("        _ => null,\n");
        builder.Append("    };\n\n");
    }

    private static void WriteHubAuthArrays(
        StringBuilder builder,
        string prefix,
        IReadOnlyList<string> policies,
        IReadOnlyList<string> failureCodes) {
        if (policies.Count > 0) {
            builder.Append("    public static readonly string[] ").Append(prefix).Append("Policies = new[] { ");
            builder.Append(string.Join(", ", policies.Select(policy => "\"" + EscapeStringLiteral(policy) + "\"")));
            builder.Append(" };\n");
        }
        if (failureCodes.Count > 0) {
            builder.Append("    public static readonly string[] ").Append(prefix).Append("FailureCodes = new[] { ");
            builder.Append(string.Join(", ", failureCodes.Select(code => "\"" + EscapeStringLiteral(code) + "\"")));
            builder.Append(" };\n");
        }
    }

    private static void WriteHubClients(
        StringBuilder builder,
        IReadOnlyList<ResolvedHub> hubs,
        IReadOnlySet<string> typeNames) {
        builder.Append("\npublic interface IPolyHubTransport\n");
        builder.Append("{\n");
        builder.Append("    global::System.Threading.Tasks.Task InvokeAsync(string method, object?[] arguments, global::System.Threading.CancellationToken cancellationToken = default);\n");
        builder.Append("    global::System.Threading.Tasks.Task<T> InvokeAsync<T>(string method, object?[] arguments, global::System.Threading.CancellationToken cancellationToken = default);\n");
        builder.Append("}\n\n");
        // #1971 / #1982: a hub failure reaches the client as the JSON error {"status","kind","code"}.
        builder.Append("public sealed record PolyHubFailure(int Status, string Kind, string Code)\n");
        builder.Append("{\n");
        builder.Append("    /// <summary>The structured hub failure an invocation exception carries, or null.</summary>\n");
        builder.Append("    public static PolyHubFailure? From(global::System.Exception exception)\n");
        builder.Append("    {\n");
        builder.Append("        global::System.ArgumentNullException.ThrowIfNull(exception);\n");
        builder.Append("        var message = exception.Message;\n");
        builder.Append("        var start = message.IndexOf(\"{\\\"status\\\":\", global::System.StringComparison.Ordinal);\n");
        builder.Append("        if (start < 0)\n");
        builder.Append("            return null;\n");
        builder.Append("        try\n");
        builder.Append("        {\n");
        builder.Append("            using var document = global::System.Text.Json.JsonDocument.Parse(message.Substring(start));\n");
        builder.Append("            var root = document.RootElement;\n");
        builder.Append("            return root.ValueKind == global::System.Text.Json.JsonValueKind.Object\n");
        builder.Append("                && root.TryGetProperty(\"status\", out var status) && status.ValueKind == global::System.Text.Json.JsonValueKind.Number && status.TryGetInt32(out var statusCode)\n");
        builder.Append("                && root.TryGetProperty(\"kind\", out var kind) && kind.ValueKind == global::System.Text.Json.JsonValueKind.String\n");
        builder.Append("                && root.TryGetProperty(\"code\", out var code) && code.ValueKind == global::System.Text.Json.JsonValueKind.String\n");
        builder.Append("                ? new PolyHubFailure(statusCode, kind.GetString()!, code.GetString()!)\n");
        builder.Append("                : null;\n");
        builder.Append("        }\n");
        builder.Append("        catch (global::System.Text.Json.JsonException)\n");
        builder.Append("        {\n");
        builder.Append("            return null;\n");
        builder.Append("        }\n");
        builder.Append("    }\n");
        builder.Append("}\n\n");
        foreach (var hub in hubs) {
            var className = EscapeIdentifier(hub.ClientName + "Client");
            builder.Append("public sealed class ").Append(className).Append("\n");
            builder.Append("{\n");
            builder.Append("    public const string Path = \"").Append(EscapeStringLiteral(hub.Path)).Append("\";\n");
            if (hub.RequiresAuthentication)
                builder.Append("    public const bool RequiresAuthentication = true;\n");
            if (hub.UnauthenticatedCode is not null)
                builder.Append("    public const string UnauthenticatedCode = \"").Append(EscapeStringLiteral(hub.UnauthenticatedCode)).Append("\";\n");
            if (hub.ForbiddenCode is not null)
                builder.Append("    public const string ForbiddenCode = \"").Append(EscapeStringLiteral(hub.ForbiddenCode)).Append("\";\n");
            WriteHubAuthArrays(builder, "", hub.Policies, hub.FailureCodes);
            foreach (var method in hub.Methods) {
                WriteHubAuthArrays(builder, EscapeIdentifier(method.Name), method.Policies, method.FailureCodes);
                if (method.UnauthenticatedCode is not null)
                    builder.Append("    public const string ").Append(EscapeIdentifier(method.Name))
                        .Append("UnauthenticatedCode = \"").Append(EscapeStringLiteral(method.UnauthenticatedCode)).Append("\";\n");
                if (method.ForbiddenCode is not null)
                    builder.Append("    public const string ").Append(EscapeIdentifier(method.Name))
                        .Append("ForbiddenCode = \"").Append(EscapeStringLiteral(method.ForbiddenCode)).Append("\";\n");
            }
            builder.Append("    private readonly IPolyHubTransport _transport;\n\n");
            builder.Append("    public ").Append(className).Append("(IPolyHubTransport transport)\n");
            builder.Append("    {\n");
            builder.Append("        global::System.ArgumentNullException.ThrowIfNull(transport);\n");
            builder.Append("        _transport = transport;\n");
            builder.Append("    }\n");
            foreach (var method in hub.Methods) {
                var parameterNames = new HashSet<string>(StringComparer.Ordinal);
                var parameters = new List<string>();
                foreach (var parameter in method.Parameters) {
                    parameterNames.Add(parameter.Name);
                    parameters.Add($"{CSharpType(parameter.Type, typeNames)} {EscapeIdentifier(parameter.Name)}");
                }
                var tokenName = "cancellationToken";
                for (var suffix = 2; !parameterNames.Add(tokenName); suffix++)
                    tokenName = "cancellationToken" + suffix.ToString(CultureInfo.InvariantCulture);
                parameters.Add($"global::System.Threading.CancellationToken {tokenName} = default");
                var args = string.Join(", ", method.Parameters.Select(parameter => EscapeIdentifier(parameter.Name)));
                builder.Append("\n    public global::System.Threading.Tasks.Task");
                if (method.Response is not null)
                    builder.Append('<').Append(CSharpType(method.Response, typeNames)).Append('>');
                builder.Append(' ').Append(EscapeIdentifier(method.Name + "Async"))
                    .Append('(').Append(string.Join(", ", parameters)).Append(") =>\n");
                builder.Append("        _transport.InvokeAsync");
                if (method.Response is not null)
                    builder.Append('<').Append(CSharpType(method.Response, typeNames)).Append('>');
                builder.Append("(\"").Append(EscapeStringLiteral(method.Name)).Append("\", [")
                    .Append(args).Append("], ").Append(tokenName).Append(");\n");
            }
            builder.Append("}\n\n");
            if (hub.Messages.Count > 0) {
                builder.Append("public static class ").Append(EscapeIdentifier(hub.ClientName + "Messages")).Append("\n{\n");
                foreach (var message in hub.Messages)
                    builder.Append("    public const string ").Append(EscapeIdentifier(message.Name))
                        .Append(" = \"").Append(EscapeStringLiteral(message.Name)).Append("\";\n");
                builder.Append("}\n\n");
            }
        }
    }

    private static void WriteClientMethod(
        StringBuilder builder,
        ResolvedOperation operation,
        IReadOnlySet<string> typeNames,
        IReadOnlySet<string> enumNames,
        string problemName) {
        var usedParameters = new HashSet<string>(
            operation.PathParameters.Select(parameter => parameter.Name),
            StringComparer.Ordinal);
        string FreshParameter(string preferred) {
            if (usedParameters.Add(preferred))
                return preferred;
            for (var suffix = 2; ; suffix++) {
                var candidate = preferred + suffix.ToString(CultureInfo.InvariantCulture);
                if (usedParameters.Add(candidate))
                    return candidate;
            }
        }

        var requestName = operation.Request is null ? null : FreshParameter("request");
        var cancellationName = FreshParameter("cancellationToken");
        var reserved = new HashSet<string>(usedParameters, StringComparer.Ordinal);
        string FreshLocal(string preferred) {
            if (reserved.Add(preferred))
                return preferred;
            for (var suffix = 2; ; suffix++) {
                var candidate = preferred + suffix.ToString(CultureInfo.InvariantCulture);
                if (reserved.Add(candidate))
                    return candidate;
            }
        }

        var pathName = FreshLocal("path");
        var httpRequestName = FreshLocal("httpRequest");
        var responseName = FreshLocal("response");
        var problemVar = FreshLocal("problem");
        var streamName = FreshLocal("stream");

        var parameters = new List<string>();
        foreach (var parameter in operation.PathParameters)
            parameters.Add($"{CSharpType(parameter.Type, typeNames)} {EscapeIdentifier(parameter.Name)}");
        if (requestName is not null)
            parameters.Add($"{CSharpType(operation.Request!, typeNames)} {requestName}");
        parameters.Add($"global::System.Threading.CancellationToken {cancellationName} = default");
        var returnType = operation.Response is null
            ? "global::System.Threading.Tasks.Task"
            : $"global::System.Threading.Tasks.Task<{CSharpType(operation.Response, typeNames)}>";

        builder.Append('\n');
        builder.Append("    public async ").Append(returnType).Append(' ').Append(operation.OperationId)
            .Append('(').Append(string.Join(", ", parameters)).Append(")\n");
        builder.Append("    {\n");
        builder.Append("        var ").Append(pathName).Append(" = ");
        builder.Append(PathExpression(operation)).Append(";\n");
        builder.Append("        using var ").Append(httpRequestName).Append(" = new global::System.Net.Http.HttpRequestMessage(global::System.Net.Http.HttpMethod.")
            .Append(HttpMethodName(operation.Method)).Append(", ").Append(pathName).Append(");\n");
        if (requestName is not null)
            builder.Append("        ").Append(httpRequestName).Append(".Content = global::System.Net.Http.Json.JsonContent.Create(")
                .Append(requestName).Append(", options: JsonOptions);\n");
        builder.Append("        using var ").Append(responseName).Append(" = await _http.SendAsync(")
            .Append(httpRequestName).Append(", global::System.Net.Http.HttpCompletionOption.ResponseHeadersRead, ")
            .Append(cancellationName).Append(").ConfigureAwait(false);\n");
        builder.Append("        if (").Append(responseName).Append(".IsSuccessStatusCode)\n");
        builder.Append("        {\n");
        if (operation.Response is null) {
            builder.Append("            return;\n");
        }
        else {
            var nullable = IsNullable(operation.Response);
            var underlying = nullable ? operation.Response[..^1] : operation.Response;
            var generic = CSharpType(underlying, typeNames) + (IsValueType(underlying, enumNames) ? "?" : "");
            builder.Append("            using var ").Append(streamName).Append(" = await ")
                .Append(responseName).Append(".Content.ReadAsStreamAsync(").Append(cancellationName).Append(").ConfigureAwait(false);\n");
            var read = $"await global::System.Text.Json.JsonSerializer.DeserializeAsync<{generic}>({streamName}, JsonOptions, {cancellationName}).ConfigureAwait(false)";
            if (nullable)
                builder.Append("            return ").Append(read).Append(";\n");
            else
                builder.Append("            return ").Append(read)
                    .Append(" ?? throw new global::System.InvalidOperationException(\"The response body was empty.\");\n");
        }
        builder.Append("        }\n");
        builder.Append("        var ").Append(problemVar).Append(" = await ReadProblemAsync(")
            .Append(responseName).Append(", ").Append(cancellationName).Append(").ConfigureAwait(false);\n");
        if (operation.NotFoundNullCode is not null && IsNullable(operation.Response ?? "")) {
            builder.Append("        if (").Append(responseName).Append(".StatusCode == global::System.Net.HttpStatusCode.NotFound && ")
                .Append(problemVar).Append("?.Code == \"").Append(EscapeStringLiteral(operation.NotFoundNullCode)).Append("\")\n");
            builder.Append("        {\n");
            builder.Append("            return null;\n");
            builder.Append("        }\n");
        }
        builder.Append("        throw new PolyApiException((int)").Append(responseName).Append(".StatusCode, ")
            .Append(problemVar).Append(");\n");
        builder.Append("    }\n");
    }

    private static string PathExpression(ResolvedOperation operation) {
        if (operation.PathParameters.Count == 0)
            return "\"" + EscapeStringLiteral(operation.Path) + "\"";
        var builder = new StringBuilder("$\"");
        var path = operation.Path;
        var index = 0;
        while (index < path.Length) {
            var open = path.IndexOf('{', index);
            if (open < 0) {
                builder.Append(EscapeInterpolatedLiteral(path[index..]));
                break;
            }
            builder.Append(EscapeInterpolatedLiteral(path[index..open]));
            var close = path.IndexOf('}', open + 1);
            if (close < 0) {
                builder.Append(EscapeInterpolatedLiteral(path[open..]));
                break;
            }
            var name = path[(open + 1)..close];
            builder.Append("{EscapePath(").Append(EscapeIdentifier(name)).Append(")}");
            index = close + 1;
        }
        builder.Append('"');
        return builder.ToString();
    }

    private static string EscapeInterpolatedLiteral(string text) =>
        EscapeStringLiteral(text).Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);

    private static string HttpMethodName(string method) => method.ToUpperInvariant() switch {
        "GET" => "Get",
        "POST" => "Post",
        "PUT" => "Put",
        "DELETE" => "Delete",
        "PATCH" => "Patch",
        "HEAD" => "Head",
        "OPTIONS" => "Options",
        _ => throw new InvalidOperationException($"Unknown HTTP method '{method}'."),
    };
}