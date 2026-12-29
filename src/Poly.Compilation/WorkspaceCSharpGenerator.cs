using System.Text;

using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Extensions.CSharp;
using Poly.Extensions.Storage;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Compilation;

/// <summary>One generated workspace file relative to the <c>poly build</c> output directory.</summary>
public sealed record WorkspaceGeneratedFile(string RelativePath, string Text);

/// <summary>The workspace-level C# files generated alongside the per-domain projects.</summary>
public sealed record WorkspaceCSharpPlan(
    IReadOnlyList<WorkspaceGeneratedFile> Files,
    IReadOnlySet<string> ConsumerDomains,
    IReadOnlySet<string> ProjectDomains);

/// <summary>
/// #1518 v1.3 workspace C# projection: a generated <c>Contracts</c> project (one namespace per
/// contract owner carrying exported enums, value types, payload/event records, entity reference
/// records and bound operation ports), and a <c>Host</c> composition project that references every
/// domain project and wires typed synchronous in-context event/operation dispatch adapters.
/// Owned-domain event propagation dispatches synchronously in the caller's execution context
/// (default) and fails fast: a missing handler is detected before any handler runs, and the first
/// failed handler stops the fan-out so a transactional boundary can roll the step back. The
/// transactional outbox contract is an explicit storage-transaction port for external/async
/// boundaries (third-party APIs or cross-service relays) and the Host never emits an in-memory
/// outbox queue. No domain project merges another domain's entities or shares a DbContext; a
/// consumer project references only the contracts project.
/// </summary>
public static class WorkspaceCSharpGenerator {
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

    public static WorkspaceCSharpPlan Plan(IReadOnlyList<CompileResult> workspaceUnits) {
        ArgumentNullException.ThrowIfNull(workspaceUnits);
        var domains = workspaceUnits
            .Where(unit => unit.Domain is not null)
            .Select(unit => new DomainEntry(
                unit.Domain!,
                unit.Domain!.Name.ToLowerInvariant(),
                HasGeneratedHandlers(unit),
                unit.Analysis,
                HasGeneratedDbContext(unit),
                unit.Catalog))
            .OrderBy(entry => entry.Domain.Name, StringComparer.Ordinal)
            .ToList();
        var surfaceIndex = BuildSurfaceIndex(domains);
        var surfaces = surfaceIndex.ByContract;
        var domainSurfaces = surfaceIndex.ByDomain;
        var referencedAccess = ReferencedAccessMembers(workspaceUnits);

        var projectDomains = ProjectDomainNames(domains, workspaceUnits);
        var outboxPlans = BuildOutboxPlans(domains, surfaces, domainSurfaces);
        var files = new List<WorkspaceGeneratedFile>();
        var contracts = new StringBuilder();
        EmitContractsCore(contracts);
        files.Add(new WorkspaceGeneratedFile("Poly.Runtime/Poly.Runtime.cs", CSharpEmit.RuntimeSource()));
        files.Add(new WorkspaceGeneratedFile("Poly.Runtime/Poly.Runtime.csproj", RuntimeProject()));
        files.Add(new WorkspaceGeneratedFile("Contracts/Contracts.cs", contracts.ToString()));
        files.Add(new WorkspaceGeneratedFile("Contracts/Contracts.csproj", ContractsProject()));
        if (EmitOutboxSnapshots(outboxPlans) is { } outboxSnapshots)
            files.Add(new WorkspaceGeneratedFile("Contracts/OutboxSnapshots.cs", outboxSnapshots));
        var eventBindings = BuildEventBindings(domains, surfaces);
        if (EmitInternalEvents(eventBindings, surfaces) is { } internalEvents)
            files.Add(new WorkspaceGeneratedFile("Contracts/InternalEvents.cs", internalEvents));
        foreach (var outbox in outboxPlans) {
            if (!projectDomains.Contains(outbox.Entry.Domain.Name))
                continue;
            files.Add(new WorkspaceGeneratedFile(
                $"{outbox.Entry.Domain.Name}/{outbox.Entry.Domain.Name}Outbox.cs", EmitDomainOutbox(outbox)));
        }

        var consumerDomains = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in domains) {
            if (!domainSurfaces.TryGetValue(entry.Domain.Name, out var surface))
                continue;
            if (!SurfaceHasContent(surface))
                continue;
            files.Add(new WorkspaceGeneratedFile(
                $"Contracts/{Escape(OwnerNamespace(surface.Name))}.cs", OwnerContracts(surface, referencedAccess)));
            if (entry.Domain.ImportedContracts.Count > 0)
                consumerDomains.Add(entry.Domain.Name);
        }

        var host = new StringBuilder();
        EmitHost(host, domains, surfaces, eventBindings);
        var integration = new StringBuilder();
        EmitHostIntegration(integration, domains, surfaces, eventBindings, referencedAccess);
        var emittedDomains = domains
            .Where(entry => projectDomains.Contains(entry.Domain.Name))
            .ToList();
        files.Add(new WorkspaceGeneratedFile("Host/Host.csproj", HostProject(emittedDomains)));
        files.Add(new WorkspaceGeneratedFile("Host/WorkspaceHost.cs", host.ToString()));
        files.Add(new WorkspaceGeneratedFile("Host/WorkspaceIntegration.cs", integration.ToString()));
        files.Add(new WorkspaceGeneratedFile("PolyWorkspace.slnx", Solution(emittedDomains)));

        return new WorkspaceCSharpPlan(files, consumerDomains, projectDomains);
    }

    private static bool HasGeneratedHandlers(CompileResult unit) =>
        unit.Domain is { } domain
        && unit.Files.Any(file => string.Equals(file.FileName, $"{domain.Name}Handlers.cs", StringComparison.Ordinal));

    private static bool HasGeneratedDbContext(CompileResult unit) =>
        unit.Domain is { } domain
        && unit.Files.Any(file => string.Equals(file.FileName, $"{domain.Name}DbContext.cs", StringComparison.Ordinal));

    private static bool SurfaceHasContent(ImportedContract surface) =>
        surface.Enums.Count > 0
        || surface.EntityKeys.Count > 0
        || surface.EntitySurfaces.Count > 0
        || surface.Types.Count > 0
        || surface.Endpoints.Count > 0;

    private static string ContractsProject() =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
        + "  <PropertyGroup>\n"
        + "    <TargetFramework>net11.0</TargetFramework>\n"
        + "    <Nullable>enable</Nullable>\n"
        + "    <ImplicitUsings>disable</ImplicitUsings>\n"
        + "    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>\n"
        + "  </PropertyGroup>\n"
        + "  <ItemGroup>\n"
        + "    <ProjectReference Include=\"../Poly.Runtime/Poly.Runtime.csproj\" />\n"
        + "  </ItemGroup>\n"
        + "</Project>\n";

    private static string RuntimeProject() =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
        + "  <PropertyGroup>\n"
        + "    <TargetFramework>net11.0</TargetFramework>\n"
        + "    <Nullable>enable</Nullable>\n"
        + "    <ImplicitUsings>disable</ImplicitUsings>\n"
        + "    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>\n"
        + "  </PropertyGroup>\n"
        + "  <ItemGroup>\n"
        + $"    <PackageReference Include=\"Microsoft.EntityFrameworkCore.Relational\" Version=\"{PersistenceEmitLibrary.EntityFrameworkCoreVersion}\" PrivateAssets=\"all\" />\n"
        + "  </ItemGroup>\n"
        + "</Project>\n";

    private static string HostProject(IReadOnlyList<DomainEntry> domains) {
        var sb = new StringBuilder();
        sb.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
        sb.AppendLine("  <PropertyGroup>");
        sb.AppendLine("    <TargetFramework>net11.0</TargetFramework>");
        sb.AppendLine("    <Nullable>enable</Nullable>");
        sb.AppendLine("    <ImplicitUsings>disable</ImplicitUsings>");
        sb.AppendLine("    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>");
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup>");
        sb.AppendLine("    <ProjectReference Include=\"../Poly.Runtime/Poly.Runtime.csproj\" />");
        sb.AppendLine("    <ProjectReference Include=\"../Contracts/Contracts.csproj\" />");
        foreach (var entry in domains)
            sb.AppendLine($"    <ProjectReference Include=\"../{Escape(entry.Domain.Name)}/{Escape(entry.Domain.Name)}.csproj\" />");
        sb.AppendLine("  </ItemGroup>");
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    private static string Solution(IReadOnlyList<DomainEntry> domains) {
        var sb = new StringBuilder();
        sb.AppendLine("<Solution>");
        sb.AppendLine("  <Project Path=\"Poly.Runtime/Poly.Runtime.csproj\" />");
        sb.AppendLine("  <Project Path=\"Contracts/Contracts.csproj\" />");
        sb.AppendLine("  <Project Path=\"Host/Host.csproj\" />");
        foreach (var entry in domains)
            sb.AppendLine($"  <Project Path=\"{Escape(entry.Domain.Name)}/{Escape(entry.Domain.Name)}.csproj\" />");
        sb.AppendLine("</Solution>");
        return sb.ToString();
    }

    private static void EmitContractsCore(StringBuilder sb) {
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using Poly.Runtime;");
        sb.AppendLine();
        sb.AppendLine("namespace Poly.Generated.Contracts;");
        sb.AppendLine();
        sb.AppendLine("public sealed record ContractCallResult");
        sb.AppendLine("{");
        sb.AppendLine("    private ContractCallResult(bool succeeded, string? errorMessage, DomainFailureKind? errorKind, string? elementPath, string? guard)");
        sb.AppendLine("    {");
        sb.AppendLine("        Succeeded = succeeded;");
        sb.AppendLine("        ErrorMessage = errorMessage;");
        sb.AppendLine("        ErrorKind = errorKind;");
        sb.AppendLine("        ElementPath = elementPath;");
        sb.AppendLine("        Guard = guard;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public bool Succeeded { get; }");
        sb.AppendLine("    public string? ErrorMessage { get; }");
        sb.AppendLine("    public DomainFailureKind? ErrorKind { get; }");
        sb.AppendLine("    public string? ElementPath { get; }");
        sb.AppendLine("    public string? Guard { get; }");
        sb.AppendLine();
        sb.AppendLine("    public static ContractCallResult Success() => new(true, null, null, null, null);");
        sb.AppendLine();
        sb.AppendLine("    public static ContractCallResult Failure(");
        sb.AppendLine("        string message,");
        sb.AppendLine("        DomainFailureKind kind = DomainFailureKind.Constraint,");
        sb.AppendLine("        string? elementPath = null,");
        sb.AppendLine("        string? guard = null) =>");
        sb.AppendLine("        new(false, message ?? throw new ArgumentNullException(nameof(message)), kind, elementPath, guard);");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("public sealed record ContractCallResult<T>");
        sb.AppendLine("{");
        sb.AppendLine("    private ContractCallResult(bool succeeded, T? value, string? errorMessage, DomainFailureKind? errorKind, string? elementPath, string? guard)");
        sb.AppendLine("    {");
        sb.AppendLine("        Succeeded = succeeded;");
        sb.AppendLine("        Value = value;");
        sb.AppendLine("        ErrorMessage = errorMessage;");
        sb.AppendLine("        ErrorKind = errorKind;");
        sb.AppendLine("        ElementPath = elementPath;");
        sb.AppendLine("        Guard = guard;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public bool Succeeded { get; }");
        sb.AppendLine("    public T? Value { get; }");
        sb.AppendLine("    public string? ErrorMessage { get; }");
        sb.AppendLine("    public DomainFailureKind? ErrorKind { get; }");
        sb.AppendLine("    public string? ElementPath { get; }");
        sb.AppendLine("    public string? Guard { get; }");
        sb.AppendLine();
        sb.AppendLine("    public static ContractCallResult<T> Success(T value) => new(true, value, null, null, null, null);");
        sb.AppendLine();
        sb.AppendLine("    public static ContractCallResult<T> Failure(");
        sb.AppendLine("        string message,");
        sb.AppendLine("        DomainFailureKind kind = DomainFailureKind.Constraint,");
        sb.AppendLine("        string? elementPath = null,");
        sb.AppendLine("        string? guard = null) =>");
        sb.AppendLine("        new(false, default, message ?? throw new ArgumentNullException(nameof(message)), kind, elementPath, guard);");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("public enum OutboxBoundaryKind");
        sb.AppendLine("{");
        sb.AppendLine("    ThirdPartyApi = 1,");
        sb.AppendLine("    CrossServiceRelay = 2,");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("public static class TransactionalOutboxBoundary");
        sb.AppendLine("{");
        sb.AppendLine("    public static void RequireExternal(OutboxBoundaryKind boundary)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (boundary != OutboxBoundaryKind.ThirdPartyApi && boundary != OutboxBoundaryKind.CrossServiceRelay)");
        sb.AppendLine("            throw new ArgumentOutOfRangeException(nameof(boundary), \"A transactional outbox is only valid at an external/async boundary.\");");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static void RequireAppendInTransaction(IStorageUnitOfWork? unitOfWork, OutboxBoundaryKind boundary)");
        sb.AppendLine("    {");
        sb.AppendLine("        RequireExternal(boundary);");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(unitOfWork);");
        sb.AppendLine("        if (!unitOfWork.IsActive)");
        sb.AppendLine("            throw new InvalidOperationException(\"A transactional outbox record must be appended in the producer's active storage transaction/unit of work.\");");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("public interface IStorageUnitOfWork");
        sb.AppendLine("{");
        sb.AppendLine("    bool IsActive { get; }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("public sealed record TransactionalOutboxRecord(");
        sb.AppendLine("    string EventId,");
        sb.AppendLine("    string ProducerDomain,");
        sb.AppendLine("    string EventName,");
        sb.AppendLine("    string IdempotencyKey,");
        sb.AppendLine("    string PayloadType,");
        sb.AppendLine("    string PayloadJson,");
        sb.AppendLine("    string? AggregateType = null,");
        sb.AppendLine("    string? AggregateId = null,");
        sb.AppendLine("    string? EntitySnapshotJson = null);");
        sb.AppendLine();
        sb.AppendLine("public abstract class TransactionalOutbox");
        sb.AppendLine("{");
        sb.AppendLine("    protected TransactionalOutbox(OutboxBoundaryKind boundary)");
        sb.AppendLine("    {");
        sb.AppendLine("        TransactionalOutboxBoundary.RequireExternal(boundary);");
        sb.AppendLine("        Boundary = boundary;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public OutboxBoundaryKind Boundary { get; }");
        sb.AppendLine();
        sb.AppendLine("    public void AppendInTransaction(IStorageUnitOfWork unitOfWork, TransactionalOutboxRecord record)");
        sb.AppendLine("    {");
        sb.AppendLine("        TransactionalOutboxBoundary.RequireAppendInTransaction(unitOfWork, Boundary);");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(record);");
        sb.AppendLine("        AppendCore(unitOfWork, record);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    protected abstract void AppendCore(IStorageUnitOfWork unitOfWork, TransactionalOutboxRecord record);");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("public sealed record EventEnvelope<TPayload>(");
        sb.AppendLine("    string EventId,");
        sb.AppendLine("    string ProducerDomain,");
        sb.AppendLine("    string EventName,");
        sb.AppendLine("    string IdempotencyKey,");
        sb.AppendLine("    TPayload Payload,");
        sb.AppendLine("    string AggregateId = \"\");");
        sb.AppendLine();
    }

    private static string OwnerContracts(
        ImportedContract surface, IReadOnlySet<CrossDomainAccessPlan.AccessMemberReference> referencedAccess) {
        var ns = $"Poly.Generated.{Escape(OwnerNamespace(surface.Name))}";
        var body = new StringBuilder();
        body.AppendLine($"namespace {ns};");
        body.AppendLine();
        var operations = surface.Endpoints
            .Where(endpoint => endpoint.Kind == ContractEndpointKind.Operation)
            .OrderBy(endpoint => endpoint.Name, StringComparer.Ordinal)
            .ToList();
        var sb = body;
        foreach (var enumType in surface.Enums.OrderBy(e => e.Name, StringComparer.Ordinal)) {
            sb.AppendLine($"public enum {Escape(enumType.Name)}");
            sb.AppendLine("{");
            var members = enumType.MemberNames.ToList();
            for (var i = 0; i < members.Count; i++)
                sb.AppendLine($"    {Escape(members[i])} = {i}{(i < members.Count - 1 ? "," : "")}");
            sb.AppendLine("}");
            sb.AppendLine();
        }
        // Contract value and entity-reference records are small immutable payloads, so they are
        // readonly record structs: value equality/hash and no per-instance heap allocation, while
        // System.Text.Json (including nullable `T?` and `required` presence checks) and the generated
        // domain/host code keep the same object-initializer shape. A type that needs inheritance or
        // reference identity would have to remain a record class; none does on the contract surface.
        foreach (var entityKey in surface.EntityKeys.OrderBy(e => e.Entity, StringComparer.Ordinal)) {
            var members = ContractValueShape.EntityReferenceMembers(surface, entityKey);
            sb.AppendLine($"public readonly record struct {Escape(entityKey.ReferenceTypeName)}");
            sb.AppendLine("{");
            foreach (var member in members)
                sb.AppendLine($"    public required {MapType(member.TypeName, surface.Name)} {Escape(member.Name)} {{ get; init; }}");
            sb.AppendLine("}");
            sb.AppendLine();
        }
        foreach (var valueType in surface.Types.OrderBy(t => t.Name, StringComparer.Ordinal)) {
            var members = ContractValueShape.Members(surface, valueType);
            sb.AppendLine($"public readonly record struct {Escape(valueType.Name)}");
            sb.AppendLine("{");
            foreach (var member in members) {
                var mapped = MapType(member.TypeName, surface.Name);
                if (member.IsEnum)
                    mapped += "?";
                sb.AppendLine($"    public required {mapped} {Escape(member.Name)} {{ get; init; }}");
            }
            sb.AppendLine("}");
            sb.AppendLine();
        }
        var hasAccessInterfaces = false;
        foreach (var entitySurface in surface.EntitySurfaces.OrderBy(e => e.Entity, StringComparer.Ordinal)) {
            var key = surface.EntityKeys.FirstOrDefault(candidate =>
                string.Equals(candidate.Entity, entitySurface.Entity, StringComparison.Ordinal));
            if (key is null)
                continue;
            var interfaceName = CrossDomainPorts.InterfaceName(surface, entitySurface);
            var referencedMethods = referencedAccess
                .Where(reference => string.Equals(reference.InterfaceName, interfaceName, StringComparison.Ordinal))
                .Select(reference => reference.InterfaceMethodName)
                .ToHashSet(StringComparer.Ordinal);
            if (referencedMethods.Count == 0)
                continue;
            hasAccessInterfaces = true;
            sb.AppendLine($"public interface {Escape(interfaceName)}");
            sb.AppendLine("{");
            foreach (var action in entitySurface.Actions
                .Where(a => referencedMethods.Contains(CrossDomainPorts.ActionMethodName(a.Name))
                    && IsContractOwnedType(surface, a.ResultType)
                    && a.Parameters.All(p => IsContractOwnedType(surface, p.TypeName)))
                .OrderBy(a => a.Name, StringComparer.Ordinal)) {
                var parameters = CrossDomainPorts.MethodParameters(key, action.Parameters);
                var parameterText = string.Join(", ", parameters.Select(parameter =>
                    $"{MapType(parameter.TypeName, surface.Name)} {Escape(parameter.Name)}")
                    .Append("CancellationToken ct = default"));
                var result = action.ResultType is null
                    ? "DomainResult"
                    : $"DomainResult<{MapType(action.ResultType, surface.Name)}>";
                sb.AppendLine($"    Task<{result}> {Escape(CrossDomainPorts.ActionAsyncMethodName(action.Name))}({parameterText});");
            }
            foreach (var field in entitySurface.Fields
                .Where(f => referencedMethods.Contains(CrossDomainPorts.FieldMethodName(f.Name))
                    && IsContractOwnedType(surface, f.TypeName))
                .OrderBy(f => f.Name, StringComparer.Ordinal)) {
                var parameters = CrossDomainPorts.MethodParameters(key, []);
                var parameterText = string.Join(", ", parameters.Select(parameter =>
                    $"{MapType(parameter.TypeName, surface.Name)} {Escape(parameter.Name)}")
                    .Append("CancellationToken ct = default"));
                var fieldType = MapType(field.TypeName, surface.Name) + (field.IsOptional ? "?" : "");
                sb.AppendLine($"    Task<DomainResult<{fieldType}>> {Escape(CrossDomainPorts.FieldAsyncMethodName(field.Name))}({parameterText});");
            }
            foreach (var policy in entitySurface.Policies
                .Where(p => referencedMethods.Contains(CrossDomainPorts.PolicyMethodName(p)))
                .OrderBy(p => p, StringComparer.Ordinal)) {
                var parameters = CrossDomainPorts.MethodParameters(key, []);
                var parameterText = string.Join(", ", parameters.Select(parameter =>
                    $"{MapType(parameter.TypeName, surface.Name)} {Escape(parameter.Name)}")
                    .Append("CancellationToken ct = default"));
                sb.AppendLine($"    Task<DomainResult<bool>> {Escape(CrossDomainPorts.PolicyAsyncMethodName(policy))}({parameterText});");
            }
            sb.AppendLine("}");
            sb.AppendLine();
        }
        if (operations.Count > 0) {
            sb.AppendLine($"public interface I{Escape(OwnerNamespace(surface.Name))}Operations");
            sb.AppendLine("{");
            foreach (var endpoint in operations) {
                var result = OperationResultType(endpoint, surface.Name);
                var parameterType = MapType(endpoint.PayloadType.TypeName, surface.Name);
                var parameter = OperationParameterName(endpoint);
                sb.AppendLine($"    {result} {MethodName(endpoint.Name)}({parameterType} {parameter}) =>");
                sb.AppendLine($"        {OperationFailureTypeWithOwner(endpoint, surface.Name)}.Failure(");
                sb.AppendLine($"            \"Operation '{surface.Name}.{endpoint.Name}' is not bound in this workspace.\",");
                sb.AppendLine("            DomainFailureKind.MissingHandler);");
                if (!ReferenceEquals(endpoint, operations[^1]))
                    sb.AppendLine();
            }
            sb.AppendLine("}");
        }
        var bodyText = sb.ToString();
        var output = new StringBuilder();
        output.AppendLine("// <auto-generated/>");
        output.AppendLine();
        output.AppendLine("#nullable enable");
        output.AppendLine();
        if (UsesSystemContractType(bodyText))
            output.AppendLine("using System;");
        if (operations.Count > 0)
            output.AppendLine("using Poly.Generated.Contracts;");
        if (hasAccessInterfaces) {
            output.AppendLine("using System.Threading;");
            output.AppendLine("using System.Threading.Tasks;");
        }
        if (operations.Count > 0 || hasAccessInterfaces)
            output.AppendLine("using Poly.Runtime;");
        if (UsesSystemContractType(bodyText) || operations.Count > 0 || hasAccessInterfaces)
            output.AppendLine();
        output.Append(bodyText);
        return output.ToString();
    }

    private static bool IsContractOwnedType(ImportedContract surface, string? typeName) {
        if (typeName is null || ContractValueShape.IsBuiltInClrType(typeName))
            return true;
        return surface.Types.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
            || surface.Enums.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
            || surface.EntityKeys.Any(key => string.Equals(key.ReferenceTypeName, typeName, StringComparison.Ordinal));
    }

    private static bool UsesSystemContractType(string text) =>
        new[] { "DateTime", "DateTimeOffset", "DateOnly", "TimeOnly", "TimeSpan", "Guid" }
            .Any(name => ReferencesIdentifier(text, name));

    private static bool ReferencesIdentifier(string text, string identifier) {
        for (var index = text.IndexOf(identifier, StringComparison.Ordinal);
             index >= 0;
             index = text.IndexOf(identifier, index + 1, StringComparison.Ordinal)) {
            var before = index == 0 || !(char.IsLetterOrDigit(text[index - 1]) || text[index - 1] == '_');
            var afterIndex = index + identifier.Length;
            var after = afterIndex == text.Length || !(char.IsLetterOrDigit(text[afterIndex]) || text[afterIndex] == '_');
            if (before && after)
                return true;
        }
        return false;
    }

    private static string OperationResultType(ContractEndpoint endpoint, string owner) =>
        endpoint.ResultType is null
            ? "ContractCallResult"
            : $"ContractCallResult<{MapType(endpoint.ResultType.TypeName, owner)}>";


    /// <summary>
    /// For every workspace domain, the contract-owned type names (keyed by bare type name) and the
    /// fully qualified <c>Contracts</c> type each maps to. A workspace domain project emits a
    /// project-wide using alias for each and omits the duplicate local declaration.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ContractAliasesByDomain(
        IReadOnlyList<CompileResult> workspaceUnits) {
        ArgumentNullException.ThrowIfNull(workspaceUnits);
        var domains = workspaceUnits
            .Where(unit => unit.Domain is not null)
            .Select(unit => new DomainEntry(unit.Domain!, unit.Domain!.Name.ToLowerInvariant()))
            .OrderBy(entry => entry.Domain.Name, StringComparer.Ordinal)
            .ToList();
        var surfaceIndex = BuildSurfaceIndex(domains);
        var surfaces = surfaceIndex.ByContract;
        var domainSurfaces = surfaceIndex.ByDomain;
        var referencedAccess = ReferencedAccessMembers(workspaceUnits);
        var emittedInterfaces = referencedAccess
            .Select(reference => reference.InterfaceName)
            .ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var entry in domains) {
            var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
            void AddSurface(ImportedContract surface) {
                var ns = $"global::Poly.Generated.{Escape(OwnerNamespace(surface.Name))}";
                foreach (var enumType in surface.Enums)
                    aliases.TryAdd(enumType.Name, $"{ns}.{Escape(enumType.Name)}");
                foreach (var valueType in surface.Types)
                    aliases.TryAdd(valueType.Name, $"{ns}.{Escape(valueType.Name)}");
                foreach (var key in surface.EntityKeys)
                    aliases.TryAdd(key.ReferenceTypeName, $"{ns}.{Escape(key.ReferenceTypeName)}");
                foreach (var entitySurface in surface.EntitySurfaces) {
                    if (!surface.EntityKeys.Any(key =>
                            string.Equals(key.Entity, entitySurface.Entity, StringComparison.Ordinal)))
                        continue;
                    var interfaceName = CrossDomainPorts.InterfaceName(surface, entitySurface);
                    if (emittedInterfaces.Contains(interfaceName))
                        aliases.TryAdd(interfaceName, $"{ns}.{Escape(interfaceName)}");
                }
            }
            if (domainSurfaces.TryGetValue(entry.Domain.Name, out var own))
                AddSurface(own);
            foreach (var contract in entry.Domain.ImportedContracts.OrderBy(c => c.Name, StringComparer.Ordinal)) {
                if (surfaces.TryGetValue(contract.Name, out var owner))
                    AddSurface(owner);
                if (contract.Endpoints.Any(endpoint => endpoint.Kind == ContractEndpointKind.Operation)) {
                    var ownerName = Escape(OwnerNamespace(contract.Name));
                    aliases.TryAdd($"I{ownerName}Operations",
                        $"global::Poly.Generated.{ownerName}.I{ownerName}Operations");
                }
            }
            foreach (var binding in entry.Domain.ContractBindings) {
                var contract = entry.Domain.ImportedContracts.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, binding.ContractName, StringComparison.Ordinal));
                if (contract is null || !contract.Endpoints.Any(endpoint =>
                        endpoint.Kind == ContractEndpointKind.Event
                        && (string.Equals(endpoint.Name, binding.EndpointName, StringComparison.Ordinal)
                            || string.Equals(endpoint.SourceName ?? endpoint.Name, binding.EndpointName, StringComparison.Ordinal))))
                    continue;
                var internalEventName = InternalEventFacts.InternalEventTypeName(entry.Domain, binding);
                aliases.TryAdd(internalEventName,
                    $"global::Poly.Generated.Internal.{internalEventName}");
            }
            result[entry.Domain.Name] = aliases;
        }
        return result;
    }

    /// <summary>The project-wide using-alias file a workspace domain emits for its contract-owned types.</summary>
    public static string ContractAliasSource(IReadOnlyDictionary<string, string> aliases) {
        ArgumentNullException.ThrowIfNull(aliases);
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        foreach (var (name, target) in aliases.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            sb.Append("global using ").Append(Escape(name)).Append(" = ").Append(target).AppendLine(";");
        return sb.ToString();
    }

    /// <summary>The workspace domains that own a C# project: those with entity output or local scaffolding
    /// types not moved to Contracts. A public-enum-only domain such as Kernel has neither, so it emits
    /// no empty project and no host/solution reference (#1600).</summary>
    public static IReadOnlySet<string> ProjectDomainNames(IReadOnlyList<CompileResult> workspaceUnits) {
        ArgumentNullException.ThrowIfNull(workspaceUnits);
        var domains = workspaceUnits
            .Where(unit => unit.Domain is not null)
            .Select(unit => new DomainEntry(unit.Domain!, unit.Domain!.Name.ToLowerInvariant()))
            .OrderBy(entry => entry.Domain.Name, StringComparer.Ordinal)
            .ToList();
        return ProjectDomainNames(domains, workspaceUnits);
    }

    private static IReadOnlySet<string> ProjectDomainNames(
        IReadOnlyList<DomainEntry> domains, IReadOnlyList<CompileResult> workspaceUnits) {
        var byName = workspaceUnits
            .Where(unit => unit.Domain is not null)
            .GroupBy(unit => unit.Domain!.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var aliasesByDomain = ContractAliasesByDomain(workspaceUnits);
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in domains) {
            var contractOwned = aliasesByDomain.TryGetValue(entry.Domain.Name, out var aliases)
                ? aliases.Keys.ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            if (byName.TryGetValue(entry.Domain.Name, out var unit) && NeedsProject(unit, contractOwned))
                result.Add(entry.Domain.Name);
        }
        return result;
    }

    private static bool NeedsProject(CompileResult unit, IReadOnlySet<string> contractOwned) {
        if (unit.Files.Any(file => file.FileName.EndsWith(".cs", StringComparison.Ordinal)
                && file.FileName is not ("Poly.Types.cs" or "Poly.Runtime.cs" or "GlobalUsings.cs")))
            return true;
        if (unit.Domain is not { } domain
            || unit.Session is not { } session
            || unit.Analysis is not { } analysis
            || unit.Catalog is not { } catalog)
            return false;
        var scaffolding = session.PrintScaffoldingWithout(
            domain, analysis, catalog, contractOwned, unit.AsyncContractEventHandlers);
        return !string.Equals(scaffolding.Trim(), "#nullable enable", StringComparison.Ordinal);
    }

    private sealed record SurfaceIndex(
        Dictionary<string, ImportedContract> ByContract,
        Dictionary<string, ImportedContract> ByDomain);

    private static SurfaceIndex BuildSurfaceIndex(IReadOnlyList<DomainEntry> domains) {
        var byContract = new Dictionary<string, ImportedContract>(StringComparer.Ordinal);
        var byDomain = new Dictionary<string, ImportedContract>(StringComparer.Ordinal);
        foreach (var entry in domains) {
            try {
                var surface = new InternalDomainProducer().Produce(entry.Domain);
                byContract[surface.Name] = surface;
                byDomain[entry.Domain.Name] = surface;
            }
            catch (InvalidOperationException) {
                // An unexportable domain contributes no cross-domain surface; it still gets its own project.
            }
        }
        return new SurfaceIndex(byContract, byDomain);
    }

    private sealed record EventBindingEntry(
        DomainEntry Consumer,
        ContractBinding Binding,
        string OwnerName,
        ImportedContract OwnerSurface,
        ContractEndpoint Endpoint,
        string PayloadType,
        string ProducerNamespace,
        string ProducerDomainId,
        IReadOnlyList<ContractValueMember> PayloadProperties,
        Entity? TargetEntity,
        Action? TargetAction,
        ContractEventSubscriberPlan? SubscriberPlan);

    private static List<EventBindingEntry> BuildEventBindings(
        IReadOnlyList<DomainEntry> domains,
        IReadOnlyDictionary<string, ImportedContract> surfaces) {
        var eventBindings = new List<EventBindingEntry>();
        foreach (var entry in domains) {
            var domain = entry.Domain;
            foreach (var binding in domain.ContractBindings) {
                var contract = domain.ImportedContracts.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, binding.ContractName, StringComparison.Ordinal));
                if (contract is null || !surfaces.TryGetValue(contract.Name, out var ownerSurface))
                    continue;
                var endpoint = ownerSurface.Endpoints.FirstOrDefault(candidate =>
                    candidate.Kind == ContractEndpointKind.Event
                    && (string.Equals(candidate.Name, binding.EndpointName, StringComparison.Ordinal)
                        || string.Equals(candidate.SourceName ?? candidate.Name, binding.EndpointName, StringComparison.Ordinal)));
                if (endpoint is null)
                    continue;
                var producer = domains.FirstOrDefault(candidate =>
                    string.Equals(candidate.Domain.Name, ownerSurface.SourceIdentifier, StringComparison.Ordinal))
                    ?? entry;
                var payload = MapType(endpoint.PayloadType.TypeName, contract.Name);
                var payloadValue = ownerSurface.Types.FirstOrDefault(type =>
                    string.Equals(type.Name, endpoint.PayloadType.TypeName, StringComparison.Ordinal));
                var payloadProperties = payloadValue is null
                    ? []
                    : ContractValueShape.Members(ownerSurface, payloadValue);
                var target = FindActionVariants(entry.Domain, binding.ActionName);
                var targetActions = target?.Actions ?? [];
                ContractEventSubscriberPlan? subscriberPlan = target is { } resolvedTarget && targetActions.Count > 0
                    ? ContractEventSubscriberAnalysis.Analyze(entry.Domain, binding, resolvedTarget.Entity, targetActions, entry.Analysis)
                    : null;
                if (subscriberPlan is { IsStateless: false, Relationship: null } && target is { } ownerTarget) {
                    throw new InvalidOperationException(
                        $"Event binding '{binding.Name}' on domain '{entry.Domain.Name}' does not resolve a direct relationship for stateful action '{ownerTarget.Entity.Name}.{binding.ActionName}'; analysis must reject it before generation.");
                }
                eventBindings.Add(new EventBindingEntry(
                    entry, binding, OwnerNamespace(contract.Name), ownerSurface, endpoint, payload,
                    producer.Domain.Name, producer.Id, payloadProperties, target?.Entity,
                    targetActions.Count > 0 ? targetActions[0] : null, subscriberPlan));
            }
        }
        return eventBindings;
    }

    private static string? EmitInternalEvents(
        IReadOnlyList<EventBindingEntry> bindings,
        IReadOnlyDictionary<string, ImportedContract> surfaces) {
        var planned = new List<(string Name, EventBindingEntry Item, ContractEventSubscriberPlan Plan)>();
        foreach (var item in bindings) {
            if (item.SubscriberPlan is not { } plan)
                continue;
            planned.Add((InternalEventFacts.InternalEventTypeName(item.Consumer.Domain, item.Binding), item, plan));
        }
        if (planned.Count == 0)
            return null;
        var body = new StringBuilder();
        foreach (var (name, item, plan) in planned.OrderBy(entry => entry.Name, StringComparer.Ordinal)) {
            body.AppendLine($"public sealed record {name}");
            body.AppendLine("{");
            foreach (var field in plan.Fields) {
                var type = InternalEventFieldType(item, field, surfaces);
                body.AppendLine($"    public required {type} {Escape(field.MemberName)} {{ get; init; }}");
            }
            body.AppendLine("}");
            body.AppendLine();
        }
        var bodyText = body.ToString();
        var output = new StringBuilder();
        output.AppendLine("// <auto-generated/>");
        output.AppendLine();
        output.AppendLine("#nullable enable");
        output.AppendLine();
        if (UsesSystemContractType(bodyText))
            output.AppendLine("using System;");
        output.AppendLine();
        output.AppendLine($"namespace {InternalEventFacts.Namespace};");
        output.AppendLine();
        output.Append(bodyText);
        return output.ToString();
    }

    private static string InternalEventFieldType(
        EventBindingEntry item,
        ContractEventPayloadField field,
        IReadOnlyDictionary<string, ImportedContract> surfaces) {
        var text = ContractValueShape.IsBuiltInClrType(field.TypeName)
            ? ContractValueShape.ClrTypeName(field.TypeName)
            : ResolveContractTypeName(item, field.TypeName, surfaces);
        return field.IsEnum ? text + "?" : text;
    }

    private static string ResolveContractTypeName(
        EventBindingEntry item,
        string typeName,
        IReadOnlyDictionary<string, ImportedContract> surfaces) {
        string? Resolve(ImportedContract surface) {
            var qualifies = surface.Enums.Any(candidate => string.Equals(candidate.Name, typeName, StringComparison.Ordinal))
                || surface.Types.Any(candidate => string.Equals(candidate.Name, typeName, StringComparison.Ordinal))
                || surface.EntityKeys.Any(candidate => string.Equals(candidate.ReferenceTypeName, typeName, StringComparison.Ordinal));
            return qualifies
                ? $"global::Poly.Generated.{Escape(OwnerNamespace(surface.Name))}.{Escape(typeName)}"
                : null;
        }
        if (Resolve(item.OwnerSurface) is { } own)
            return own;
        foreach (var imported in item.Consumer.Domain.ImportedContracts.OrderBy(contract => contract.Name, StringComparer.Ordinal)) {
            if (surfaces.TryGetValue(imported.Name, out var surface) && Resolve(surface) is { } resolved)
                return resolved;
        }
        foreach (var surface in surfaces.Values.OrderBy(candidate => candidate.Name, StringComparer.Ordinal)) {
            if (Resolve(surface) is { } resolved)
                return resolved;
        }
        return Escape(ContractValueShape.ClrTypeName(typeName));
    }

    private static void EmitHost(
        StringBuilder sb,
        IReadOnlyList<DomainEntry> domains,
        IReadOnlyDictionary<string, ImportedContract> surfaces,
        IReadOnlyList<EventBindingEntry> eventBindings) {
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using Poly.Generated.Contracts;");
        sb.AppendLine("using Poly.Runtime;");
        foreach (var owner in BindingOwnerUsings(eventBindings))
            sb.AppendLine($"using Poly.Generated.{Escape(owner)};");
        sb.AppendLine();
        sb.AppendLine("namespace Poly.Generated.Host;");
        sb.AppendLine();
        sb.AppendLine("public static class WorkspaceComposition");
        sb.AppendLine("{");
        sb.AppendLine("    public static IReadOnlyList<string> Domains { get; } =");
        sb.AppendLine("    [");
        foreach (var entry in domains)
            sb.AppendLine($"        \"{entry.Domain.Name}\",");
        sb.AppendLine("    ];");
        sb.AppendLine("}");
        sb.AppendLine();

        var dispatcherNames = EventDispatcherNames(eventBindings);
        foreach (var group in eventBindings
            .GroupBy(item => (item.OwnerName, item.Endpoint.Name, item.PayloadType))
            .OrderBy(group => group.Key.OwnerName, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Name, StringComparer.Ordinal)) {
            EmitEventDispatcher(sb, dispatcherNames[group.Key], group.Key.OwnerName, group.Key.Name,
                group.Key.PayloadType, group.ToList());
        }
    }

    private static IEnumerable<string> BindingOwnerUsings(
        IReadOnlyList<EventBindingEntry> eventBindings) =>
        eventBindings.Select(binding => binding.OwnerName)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal);

    private static IEnumerable<string> IntegrationOwnerUsings(
        IReadOnlyList<EventBindingEntry> eventBindings) =>
        eventBindings.Select(binding => binding.OwnerName)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal);

    private static void EmitEventDispatcher(
        StringBuilder sb, string dispatcherName, string owner, string endpointName, string payloadType,
        IReadOnlyList<EventBindingEntry> handlers) {
        sb.AppendLine($"public sealed partial class {dispatcherName}");
        sb.AppendLine("{");
        for (var index = 0; index < handlers.Count; index++) {
            var item = handlers[index];
            var handlerProperty = HandlerPropertyName(item);
            sb.AppendLine($"    public required Func<EventEnvelope<{payloadType}>, ContractCallResult> {handlerProperty} {{ get; init; }}");
            sb.AppendLine($"    public Func<EventEnvelope<{payloadType}>, global::System.Threading.CancellationToken, global::System.Threading.Tasks.Task<ContractCallResult>>? {handlerProperty}Async {{ get; init; }}");
        }
        sb.AppendLine();
        sb.AppendLine($"    public ContractCallResult Dispatch(EventEnvelope<{payloadType}> envelope)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(envelope);");
        for (var index = 0; index < handlers.Count; index++)
            sb.AppendLine($"        var handler{index} = {HandlerPropertyName(handlers[index])};");
        for (var index = 0; index < handlers.Count; index++) {
            var item = handlers[index];
            sb.AppendLine($"        if (handler{index} is null)");
            sb.AppendLine($"            return ContractCallResult.Failure(\"No handler registered for {owner}.{endpointName} -> {item.Consumer.Domain.Name}.{item.Binding.Name}.\", DomainFailureKind.MissingHandler);");
        }
        for (var index = 0; index < handlers.Count; index++) {
            sb.AppendLine($"        var result{index} = handler{index}(envelope);");
            sb.AppendLine($"        if (!result{index}.Succeeded)");
            sb.AppendLine($"            return result{index};");
        }
        sb.AppendLine("        return ContractCallResult.Success();");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    public async global::System.Threading.Tasks.Task<ContractCallResult> DispatchAsync(EventEnvelope<{payloadType}> envelope, global::System.Threading.CancellationToken ct = default)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(envelope);");
        for (var index = 0; index < handlers.Count; index++) {
            var handlerProperty = HandlerPropertyName(handlers[index]);
            sb.AppendLine($"        var handler{index} = {handlerProperty};");
            sb.AppendLine($"        var handler{index}Async = {handlerProperty}Async;");
        }
        for (var index = 0; index < handlers.Count; index++) {
            var item = handlers[index];
            sb.AppendLine($"        if (handler{index} is null && handler{index}Async is null)");
            sb.AppendLine($"            return ContractCallResult.Failure(\"No handler registered for {owner}.{endpointName} -> {item.Consumer.Domain.Name}.{item.Binding.Name}.\", DomainFailureKind.MissingHandler);");
        }
        for (var index = 0; index < handlers.Count; index++) {
            sb.AppendLine($"        var result{index} = handler{index}Async is not null");
            sb.AppendLine($"            ? await handler{index}Async(envelope, ct).ConfigureAwait(false)");
            sb.AppendLine($"            : handler{index}!(envelope);");
            sb.AppendLine($"        if (!result{index}.Succeeded)");
            sb.AppendLine($"            return result{index};");
        }
        sb.AppendLine("        return ContractCallResult.Success();");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static string HandlerPropertyName(EventBindingEntry item) =>
        $"{Escape(item.Consumer.Domain.Name)}{Escape(item.Binding.Name)}Handler";

    private static IReadOnlyList<Poly.AbstractSyntax.Nodes.TypeDefinitionNode> ProducerTypes(DomainEntry entry) {
        if (entry.Catalog is null)
            return [];
        var types = new List<Poly.AbstractSyntax.Nodes.TypeDefinitionNode>();
        foreach (var artifact in entry.Catalog.Artifacts) {
            var type = artifact.Descriptor.Id.Type;
            if (type is not ("entity" or "scaffolding"))
                continue;
            if (artifact.Payload is IReadOnlyList<Poly.AbstractSyntax.Nodes.TypeDefinitionNode> listed)
                types.AddRange(listed);
        }
        return types;
    }

    /// <summary>
    /// Re-emits any producer domain whose contract-event handler interface needs async dispatch
    /// because a bound subscriber action is async (a direct cross-domain call). Events with only
    /// synchronous subscribers are left byte-for-byte on the existing synchronous dispatch path.
    /// </summary>
    internal static void ReprintAsyncContractEventProducers(IList<CompileResult> units) {
        ArgumentNullException.ThrowIfNull(units);
        var producerDomains = new Dictionary<string, Domain>(StringComparer.Ordinal);
        foreach (var unit in units) {
            if (unit.Domain is { } domain)
                producerDomains.TryAdd(domain.Name, domain);
        }
        var asyncByProducer = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var consumer in units) {
            if (consumer.Domain is not { } consumerDomain || consumer.Catalog is null)
                continue;
            var consumerAnalysis = consumer.Session is not null && consumer.Analysis is not null
                ? consumer.Session.Compile(consumerDomain, consumer.Analysis.RequireClean()).VmAnalysis
                : null;
            var consumerPlan = consumerAnalysis is null
                ? CrossDomainAccessPlan.Create(consumerDomain, CatalogTypes(consumer.Catalog))
                : CrossDomainAccessPlan.Create(
                    consumerDomain, CatalogTypes(consumer.Catalog),
                    new HashSet<string>(StringComparer.Ordinal), consumerAnalysis);
            foreach (var binding in consumerDomain.ContractBindings) {
                var contract = consumerDomain.ImportedContracts.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, binding.ContractName, StringComparison.Ordinal));
                var endpoint = contract?.Endpoints.FirstOrDefault(candidate =>
                    candidate.Kind == ContractEndpointKind.Event
                    && (string.Equals(candidate.Name, binding.EndpointName, StringComparison.Ordinal)
                        || string.Equals(candidate.SourceName ?? candidate.Name, binding.EndpointName, StringComparison.Ordinal)));
                if (contract is null || endpoint is null)
                    continue;
                var target = FindActionVariants(consumerDomain, binding.ActionName);
                if (target is not { } found)
                    continue;
                var isAsync = found.Actions.Any(action =>
                    consumerPlan.IsAsync(found.Entity.Name, action.Name)
                    || consumerPlan.IsAsync(found.Entity.Name, InternalEventFacts.EntityActionMethodName(action.Name)));
                if (!isAsync || !producerDomains.TryGetValue(contract.SourceIdentifier, out var producer))
                    continue;
                var declaration = producer.ContractEvents.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, endpoint.Name, StringComparison.Ordinal));
                if (declaration is null)
                    continue;
                if (!asyncByProducer.TryGetValue(producer.Name, out var handlers))
                    asyncByProducer[producer.Name] = handlers = new HashSet<string>(StringComparer.Ordinal);
                handlers.Add($"I{declaration.Name}Handler");
            }
        }
        if (asyncByProducer.Count == 0)
            return;
        for (var index = 0; index < units.Count; index++) {
            var unit = units[index];
            if (unit.Domain is not { } domain
                || !asyncByProducer.TryGetValue(domain.Name, out var handlers)
                || unit.Session is not { } session
                || unit.Analysis is not { } analysis
                || unit.Catalog is null)
                continue;
            var emitted = session.EmitToCatalog(domain, analysis.RequireClean(), handlers);
            if (emitted.Refusal is { Count: > 0 } refusal)
                throw new InvalidOperationException(refusal[0]);
            units[index] = unit with {
                Files = emitted.Files,
                Catalog = emitted.Catalog,
                AsyncContractEventHandlers = handlers,
            };
        }
    }

    /// <summary>
    /// Re-emits each producer domain whose composite-key policy queries are narrowed by the
    /// workspace's actual cross-domain references, so unused <c>ByKeyAsync</c> policy methods
    /// are not left in generated handlers.
    /// </summary>
    internal static void ReprintCrossDomainProducerHandlers(IList<CompileResult> units) {
        ArgumentNullException.ThrowIfNull(units);
        var domains = units
            .Where(unit => unit.Domain is not null)
            .Select(unit => new DomainEntry(
                unit.Domain!, unit.Domain!.Name.ToLowerInvariant(), HasGeneratedHandlers(unit),
                unit.Analysis, HasGeneratedDbContext(unit), unit.Catalog))
            .OrderBy(entry => entry.Domain.Name, StringComparer.Ordinal)
            .ToList();
        var surfaceIndex = BuildSurfaceIndex(domains);
        var referencedAccess = ReferencedAccessMembers([.. units]);
        var neededByProducer = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var entry in domains) {
            var needed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ownerSurface in surfaceIndex.ByContract.Values
                .Where(surface => string.Equals(surface.SourceIdentifier, entry.Domain.Name, StringComparison.Ordinal)
                    || string.Equals(surface.Name, entry.Domain.Name, StringComparison.Ordinal))) {
                foreach (var entitySurface in ownerSurface.EntitySurfaces) {
                    var key = ownerSurface.EntityKeys.FirstOrDefault(candidate =>
                        string.Equals(candidate.Entity, entitySurface.Entity, StringComparison.Ordinal));
                    if (key is null || key.KeyFields.Count <= 1)
                        continue;
                    var interfaceName = CrossDomainPorts.InterfaceName(ownerSurface, entitySurface);
                    var referencedMethods = referencedAccess
                        .Where(reference => string.Equals(reference.InterfaceName, interfaceName, StringComparison.Ordinal))
                        .Select(reference => reference.InterfaceMethodName)
                        .ToHashSet(StringComparer.Ordinal);
                    foreach (var policy in entitySurface.Policies) {
                        if (referencedMethods.Contains(CrossDomainPorts.PolicyMethodName(policy))
                            && !IsSelfOnlyPolicy(entry, entitySurface.Entity, policy))
                            needed.Add($"{entitySurface.Entity}.{policy}");
                    }
                }
            }
            var hasCompositePolicy = entry.Domain.Types.OfType<Entity>().Any(entity =>
                entity.KeyProperties.Count > 1
                && (entity.Policies.Count > 0 || entity.Stages.Any(stage => stage.Policies.Count > 0)));
            if (hasCompositePolicy)
                neededByProducer[entry.Domain.Name] = needed;
        }
        if (neededByProducer.Count == 0)
            return;
        for (var index = 0; index < units.Count; index++) {
            var unit = units[index];
            if (unit.Domain is not { } domain
                || !neededByProducer.TryGetValue(domain.Name, out var needed)
                || unit.Session is null
                || unit.Analysis is null
                || unit.Catalog is null)
                continue;
            if (unit.Catalog.NeededCompositePolicyMethods is { } current && current.SetEquals(needed))
                continue;
            var emitted = unit.Session.EmitToCatalog(
                domain, unit.Analysis.RequireClean(), unit.AsyncContractEventHandlers, needed);
            if (emitted.Refusal is { Count: > 0 } refusal)
                throw new InvalidOperationException(refusal[0]);
            units[index] = unit with {
                Files = emitted.Files,
                Catalog = emitted.Catalog,
            };
        }
    }

    private static HashSet<CrossDomainAccessPlan.AccessMemberReference> ReferencedAccessMembers(
        IReadOnlyList<CompileResult> workspaceUnits) {
        var result = new HashSet<CrossDomainAccessPlan.AccessMemberReference>();
        foreach (var unit in workspaceUnits) {
            if (unit.Domain is null || unit.Catalog is null)
                continue;
            var plan = unit.Session is not null && unit.Analysis is not null
                ? CrossDomainAccessPlan.Create(
                    unit.Domain, CatalogTypes(unit.Catalog), unit.AsyncContractEventHandlers,
                    unit.Session.Compile(unit.Domain, unit.Analysis.RequireClean()).VmAnalysis)
                : CrossDomainAccessPlan.Create(unit.Domain, CatalogTypes(unit.Catalog), unit.AsyncContractEventHandlers);
            result.UnionWith(plan.ReferencedMembers);
        }
        return result;
    }

    private static IReadOnlyList<TypeDefinitionNode> CatalogTypes(ArtifactCatalog catalog) {
        var types = new List<TypeDefinitionNode>();
        foreach (var artifact in catalog.Artifacts) {
            var type = artifact.Descriptor.Id.Type;
            if (type is not ("entity" or "scaffolding"))
                continue;
            if (artifact.Payload is IReadOnlyList<TypeDefinitionNode> listed)
                types.AddRange(listed);
        }
        return types;
    }

    private static TypeDefinitionNode? HandlerTypeNode(DomainEntry entry, string typeName) {
        if (entry.Catalog is null)
            return null;
        var fileName = $"{entry.Domain.Name}Handlers.cs";
        foreach (var artifact in entry.Catalog.Artifacts) {
            if (artifact.Descriptor.Id.Type != GeneratedTree.Type
                || artifact.Descriptor.Id.Segments.Count != 2
                || !string.Equals(artifact.Descriptor.Id.Segments[1], fileName, StringComparison.Ordinal))
                continue;
            if (artifact.Payload is not CompilationUnitNode unit)
                continue;
            return unit.Types.FirstOrDefault(type => string.Equals(type.Name, typeName, StringComparison.Ordinal));
        }
        return null;
    }

    private static string? TypeNameOf(Poly.AbstractSyntax.Node? typeReference) => typeReference switch {
        OptionalTypeReference optional => TypeNameOf(optional.InnerType),
        NamedTypeReference named => named.TypeName,
        TypeReference reference => reference.TypeName,
        _ => null,
    };

    private static string HandlerDependencyType(DomainEntry producer, string interfaceName) {
        foreach (var imported in producer.Domain.ImportedContracts) {
            if (imported.EntitySurfaces.Any(surface =>
                    string.Equals(CrossDomainPorts.InterfaceName(imported, surface), interfaceName, StringComparison.Ordinal))) {
                var owner = OwnerNamespace(imported.Name);
                return $"global::Poly.Generated.{Escape(owner)}.{Escape(interfaceName)}";
            }
        }
        return $"global::{Escape(CSharpEmit.CSharpNamespace(producer.Domain))}.{Escape(interfaceName)}";
    }

    private static IReadOnlyList<HandlerDependency> HandlerDependencies(DomainEntry producer, string typeName) {
        var type = HandlerTypeNode(producer, typeName);
        if (type?.Constructors is not { Count: > 0 } constructors)
            return [];
        var constructor = constructors[0];
        if (constructor.Parameters is not { Count: > 0 } parameters)
            return [];
        var result = new List<HandlerDependency>();
        foreach (var parameter in parameters) {
            if (string.Equals(parameter.Name, "db", StringComparison.Ordinal))
                continue;
            if (TypeNameOf(parameter.TypeReference) is not { } interfaceName)
                continue;
            var optional = parameter.TypeReference is OptionalTypeReference || parameter.DefaultValue is not null;
            result.Add(new HandlerDependency(
                interfaceName,
                HandlerDependencyType(producer, interfaceName),
                parameter.Name,
                optional));
        }
        return [.. result
            .Where(dep => !dep.IsOptional)
            .Concat(result.Where(dep => dep.IsOptional))];
    }

    private sealed record HandlerDependency(
        string InterfaceName, string CSharpType, string ParameterName, bool IsOptional);

    private sealed record AccessAdapterEntry(
        DomainEntry Producer,
        ImportedContract OwnerSurface,
        ContractEntitySurface Surface,
        ContractEntityKey Key,
        string OwnerName,
        string InterfaceName,
        string ClassName,
        IReadOnlyList<HandlerDependency> ActionDependencies,
        IReadOnlyList<HandlerDependency> QueryDependencies,
        IReadOnlySet<string> ReferencedMethods);

    private static List<AccessAdapterEntry> BuildAccessAdapters(
        IReadOnlyList<DomainEntry> domains,
        IReadOnlyDictionary<string, ImportedContract> surfaces,
        IReadOnlySet<CrossDomainAccessPlan.AccessMemberReference> referencedAccess) {
        var entries = new List<AccessAdapterEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in domains) {
            foreach (var contract in entry.Domain.ImportedContracts.OrderBy(c => c.Name, StringComparer.Ordinal)) {
                if (!surfaces.TryGetValue(contract.Name, out var ownerSurface))
                    continue;
                var producer = domains.FirstOrDefault(candidate =>
                        string.Equals(candidate.Domain.Name, ownerSurface.SourceIdentifier, StringComparison.Ordinal))
                    ?? domains.FirstOrDefault(candidate =>
                        string.Equals(candidate.Domain.Name, contract.Name, StringComparison.Ordinal));
                if (producer is null || !producer.HasDbContext)
                    continue;
                foreach (var surface in ownerSurface.EntitySurfaces.OrderBy(s => s.Entity, StringComparer.Ordinal)) {
                    var key = ownerSurface.EntityKeys.FirstOrDefault(candidate =>
                        string.Equals(candidate.Entity, surface.Entity, StringComparison.Ordinal));
                    if (key is null)
                        continue;
                    if ((surface.Actions.Count > 0 || surface.Policies.Count > 0) && !producer.HasHandlers)
                        continue;
                    var interfaceName = CrossDomainPorts.InterfaceName(ownerSurface, surface);
                    var owner = OwnerNamespace(ownerSurface.Name);
                    var referencedMethods = referencedAccess
                        .Where(reference => string.Equals(reference.InterfaceName, interfaceName, StringComparison.Ordinal))
                        .Select(reference => reference.InterfaceMethodName)
                        .ToHashSet(StringComparer.Ordinal);
                    if (referencedMethods.Count == 0)
                        continue;
                    if (!seen.Add(owner + "\0" + interfaceName))
                        continue;
                    var actionDeps = HandlerDependencies(producer, $"{surface.Entity}Actions");
                    var queryDeps = HandlerDependencies(producer, $"{surface.Entity}Queries");
                    entries.Add(new AccessAdapterEntry(
                        producer, ownerSurface, surface, key, owner, interfaceName,
                        AccessAdapterClassName(interfaceName), actionDeps, queryDeps, referencedMethods));
                }
            }
        }
        return [.. entries
            .OrderBy(entry => entry.OwnerName, StringComparer.Ordinal)
            .ThenBy(entry => entry.ClassName, StringComparer.Ordinal)];
    }

    private static string AccessAdapterClassName(string interfaceName) {
        var stem = interfaceName.Length > 1
            && interfaceName[0] == 'I'
            && char.IsUpper(interfaceName[1])
                ? interfaceName[1..]
                : interfaceName;
        return Escape(stem + "Adapter");
    }

    private static string ContractTypeName(string typeName, string owner) =>
        ContractValueShape.IsBuiltInClrType(typeName)
            ? ContractValueShape.ClrTypeName(typeName)
            : $"global::Poly.Generated.{Escape(owner)}.{Escape(ContractValueShape.ClrTypeName(typeName))}";

    private static bool IsSelfOnlyPolicy(DomainEntry producer, string entityName, string policyName) {
        var entity = producer.Domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, entityName, StringComparison.Ordinal));
        if (entity is null)
            return false;
        var policies = entity.Policies
            .Concat(entity.Stages.SelectMany(stage => stage.Policies))
            .Where(policy => string.Equals(policy.Name, policyName, StringComparison.Ordinal))
            .ToList();
        return policies.Count > 0 && policies.All(policy => IsSelfOnlyExpression(entity, policy.Expression));
    }

    private static bool IsSelfOnlyExpression(Entity entity, DomainExpression expression) {
        switch (expression) {
            case RelationshipNavigation:
            case OwnedAccess:
            case MemberAccess:
            case Exists:
            case NotExists:
            case CountExpr:
            case AnyExpr:
            case AllExpr:
            case NoneExpr:
            case SumExpr:
                return false;
            case PropertyAccess property
                when entity.Policies.Concat(entity.Stages.SelectMany(stage => stage.Policies))
                    .Any(policy => string.Equals(policy.Name, property.Name, StringComparison.Ordinal)):
                return false;
        }
        foreach (var child in expression.Children) {
            if (child is DomainExpression nested && !IsSelfOnlyExpression(entity, nested))
                return false;
        }
        return true;
    }

    private static void EmitAccessAdapter(StringBuilder sb, AccessAdapterEntry entry) {
        var surface = entry.Surface;
        var key = entry.Key;
        var owner = entry.OwnerName;
        var producer = entry.Producer.Domain;
        var producerNamespace = $"global::{Escape(CSharpEmit.CSharpNamespace(producer))}";
        var dbContextType = $"{producerNamespace}.{Escape(producer.Name)}DbContext";
        var actionsType = $"{producerNamespace}.{Escape(surface.Entity)}Actions";
        var queriesType = $"{producerNamespace}.{Escape(surface.Entity)}Queries";
        var interfaceType = $"global::Poly.Generated.{Escape(owner)}.{Escape(entry.InterfaceName)}";
        var referencedActions = surface.Actions
            .Where(a => entry.ReferencedMethods.Contains(CrossDomainPorts.ActionMethodName(a.Name))
                && IsContractOwnedType(entry.OwnerSurface, a.ResultType)
                && a.Parameters.All(p => IsContractOwnedType(entry.OwnerSurface, p.TypeName)))
            .OrderBy(a => a.Name, StringComparer.Ordinal)
            .ToList();
        var referencedFields = surface.Fields
            .Where(f => entry.ReferencedMethods.Contains(CrossDomainPorts.FieldMethodName(f.Name))
                && IsContractOwnedType(entry.OwnerSurface, f.TypeName))
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .ToList();
        var referencedPolicies = surface.Policies
            .Where(p => entry.ReferencedMethods.Contains(CrossDomainPorts.PolicyMethodName(p)))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        var inMemoryPolicies = referencedPolicies
            .Where(policy => IsSelfOnlyPolicy(entry.Producer, surface.Entity, policy))
            .ToHashSet(StringComparer.Ordinal);
        var queryPolicies = referencedPolicies
            .Where(policy => !inMemoryPolicies.Contains(policy))
            .ToList();
        var needsActions = referencedActions.Count > 0;
        var needsQueries = queryPolicies.Count > 0;
        var actionDeps = needsActions ? entry.ActionDependencies : [];
        var queryDeps = needsQueries ? entry.QueryDependencies : [];
        var allDeps = actionDeps.Concat(queryDeps)
            .GroupBy(dep => dep.ParameterName + "\0" + dep.InterfaceName, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(dep => dep.IsOptional)
            .ThenBy(dep => dep.ParameterName, StringComparer.Ordinal)
            .ToList();
        string DepParamName(HandlerDependency dep) => Escape(dep.ParameterName);
        string DepDeclaration(HandlerDependency dep) =>
            $"{dep.CSharpType}{(dep.IsOptional ? "?" : "")} {DepParamName(dep)}{(dep.IsOptional ? " = null" : "")}";
        string CtorExtraParameters() => allDeps.Count == 0
            ? ""
            : ", " + string.Join(", ", allDeps.Select(DepDeclaration));
        string CtorExtraArguments() => allDeps.Count == 0
            ? ""
            : ", " + string.Join(", ", allDeps.Select(DepParamName));
        string FactoryArgs(IReadOnlyList<HandlerDependency> deps) =>
            string.Join(", ", new[] { "db" }.Concat(deps.Select(dep =>
                $"{DepParamName(dep)}: {DepParamName(dep)}")));
        sb.AppendLine($"public sealed class {entry.ClassName} : {interfaceType}");
        sb.AppendLine("{");
        sb.AppendLine($"    private readonly Func<{dbContextType}> _dbContextFactory;");
        if (needsActions)
            sb.AppendLine($"    private readonly Func<{dbContextType}, {actionsType}> _actionsFactory;");
        if (needsQueries)
            sb.AppendLine($"    private readonly Func<{dbContextType}, {queriesType}> _queriesFactory;");
        sb.AppendLine();
        if (needsActions || needsQueries) {
            sb.AppendLine($"    public {entry.ClassName}(Func<{dbContextType}> dbContextFactory{CtorExtraParameters()})");
            sb.Append($"        : this(dbContextFactory");
            if (needsActions)
                sb.Append($", db => new {actionsType}({FactoryArgs(actionDeps)})");
            if (needsQueries)
                sb.Append($", db => new {queriesType}({FactoryArgs(queryDeps)})");
            sb.AppendLine(")");
            sb.AppendLine("    {");
            sb.AppendLine("    }");
        }
        else {
            sb.AppendLine($"    public {entry.ClassName}(Func<{dbContextType}> dbContextFactory)");
            sb.AppendLine("    {");
            sb.AppendLine("        ArgumentNullException.ThrowIfNull(dbContextFactory);");
            sb.AppendLine("        _dbContextFactory = dbContextFactory;");
            sb.AppendLine("    }");
        }
        sb.AppendLine();
        sb.AppendLine($"    public {entry.ClassName}(DbContextOptions<{dbContextType}> options{CtorExtraParameters()})");
        sb.AppendLine($"        : this(() => new {dbContextType}(options){CtorExtraArguments()})");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(options);");
        sb.AppendLine("    }");
        if (needsActions || needsQueries) {
            sb.AppendLine();
            sb.AppendLine($"    public {entry.ClassName}(");
            sb.AppendLine($"        Func<{dbContextType}> dbContextFactory,");
            if (needsActions)
                sb.AppendLine($"        Func<{dbContextType}, {actionsType}> actionsFactory{(needsQueries ? "," : ")")}");
            if (needsQueries)
                sb.AppendLine($"        Func<{dbContextType}, {queriesType}> queriesFactory)");
            sb.AppendLine("    {");
            sb.AppendLine("        ArgumentNullException.ThrowIfNull(dbContextFactory);");
            if (needsActions)
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(actionsFactory);");
            if (needsQueries)
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(queriesFactory);");
            sb.AppendLine("        _dbContextFactory = dbContextFactory;");
            if (needsActions)
                sb.AppendLine("        _actionsFactory = actionsFactory;");
            if (needsQueries)
                sb.AppendLine("        _queriesFactory = queriesFactory;");
            sb.AppendLine("    }");
        }

        var nullableKeyNames = key.KeyFields
            .Where(field => ContractValueShape.IsBuiltInClrType(field.TypeName)
                && ContractValueShape.ClrTypeName(field.TypeName) is "string" or "byte[]")
            .Select(field => Escape(field.Name))
            .ToList();
        void EmitKeyGuard(string resultType) {
            if (nullableKeyNames.Count == 0)
                return;
            sb.AppendLine($"        if ({string.Join(" || ", nullableKeyNames.Select(name => $"{name} is null"))})");
            sb.AppendLine($"            return {resultType}.Failure(DomainFailure.MissingTarget(\"{EscapeString(surface.Entity)} not found.\", \"{EscapeString(CrossDomainPorts.MissingTargetPath(key))}\"));");
        }
        var keyArgumentList = string.Join(", ", key.KeyFields.Select(field => Escape(field.Name)));
        var entityType = $"{producerNamespace}.{Escape(surface.Entity)}";

        foreach (var action in referencedActions) {
            var parameters = CrossDomainPorts.MethodParameters(key, action.Parameters);
            var declarations = string.Join(", ", parameters.Select(p =>
                $"{ContractTypeName(p.TypeName, owner)} {Escape(p.Name)}")
                .Append("CancellationToken ct = default"));
            var resultType = action.ResultType is null
                ? "DomainResult"
                : $"DomainResult<{ContractTypeName(action.ResultType, owner)}>";
            var arguments = string.Join(", ", parameters.Select(p => Escape(p.Name)).Append("ct"));
            var handlerName = Escape(DomainTypeMapping.ToPascalCase(action.Name)
                + (key.KeyFields.Count == 1 ? "Async" : "ByKeyAsync"));
            sb.AppendLine();
            sb.AppendLine($"    public async Task<{resultType}> {Escape(CrossDomainPorts.ActionAsyncMethodName(action.Name))}({declarations})");
            sb.AppendLine("    {");
            EmitKeyGuard(resultType);
            if (!action.IsReadOnly)
                sb.AppendLine("        CrossDomainReadCache.Invalidate();");
            sb.AppendLine("        using var db = _dbContextFactory();");
            if (!action.IsReadOnly) {
                sb.AppendLine($"        var transactionFailure = PolyRuntimeStorage.RequireAmbientTransaction(db, \"{EscapeString($"{surface.Entity}.{action.Name}")}\");");
                sb.AppendLine("        if (transactionFailure is not null)");
                sb.AppendLine($"            return {resultType}.Failure(transactionFailure);");
            }
            else {
                sb.AppendLine("        PolyRuntimeStorage.JoinAmbientTransaction(db);");
            }
            sb.AppendLine($"        var actions = _actionsFactory(db);");
            if (!action.IsReadOnly) {
                sb.AppendLine($"        var __result = await PolyRuntimeStorage.RunEventTransactionAsync(db, async () => await actions.{handlerName}({arguments}).ConfigureAwait(false), ct).ConfigureAwait(false);");
                sb.AppendLine("        CrossDomainReadCache.Invalidate();");
                sb.AppendLine("        return __result;");
            }
            else {
                sb.AppendLine($"        return await actions.{handlerName}({arguments}).ConfigureAwait(false);");
            }
            sb.AppendLine("    }");
        }
        foreach (var field in referencedFields) {
            var keyParameters = CrossDomainPorts.MethodParameters(key, []);
            var declarations = string.Join(", ", keyParameters.Select(p =>
                $"{ContractTypeName(p.TypeName, owner)} {Escape(p.Name)}")
                .Append("CancellationToken ct = default"));
            var fieldType = ContractTypeName(field.TypeName, owner) + (field.IsOptional ? "?" : "");
            var predicate = string.Join(" && ", key.KeyFields.Select(keyField =>
                $"x.{Escape(DomainTypeMapping.ToPascalCase(keyField.Name))} == {Escape(keyField.Name)}"));
            var propertyName = Escape(DomainTypeMapping.ToPascalCase(field.Name));
            sb.AppendLine();
            sb.AppendLine($"    public async Task<DomainResult<{fieldType}>> {Escape(CrossDomainPorts.FieldAsyncMethodName(field.Name))}({declarations})");
            sb.AppendLine("    {");
            EmitKeyGuard($"DomainResult<{fieldType}>");
            sb.AppendLine($"        var __cacheKey = CrossDomainReadCache.CacheKey(\"{EscapeString(entry.InterfaceName + ".Row")}\", {keyArgumentList});");
            sb.AppendLine($"        if (!CrossDomainReadCache.TryGet<{entityType}>(__cacheKey, out var row))");
            sb.AppendLine("        {");
            sb.AppendLine("            using var db = _dbContextFactory();");
            sb.AppendLine("            PolyRuntimeStorage.JoinAmbientTransaction(db);");
            sb.AppendLine($"            var __loaded = await db.Set<{entityType}>()");
            sb.AppendLine("                .AsNoTracking()");
            sb.AppendLine($"                .SingleOrDefaultAsync(x => {predicate}, ct)");
            sb.AppendLine("                .ConfigureAwait(false);");
            sb.AppendLine("            CrossDomainReadCache.Set(__cacheKey, __loaded);");
            sb.AppendLine("            row = __loaded;");
            sb.AppendLine("        }");
            sb.AppendLine("        if (row is null)");
            sb.AppendLine($"            return DomainResult<{fieldType}>.Failure(DomainFailure.MissingTarget(\"{EscapeString(surface.Entity)} not found.\", \"{EscapeString(CrossDomainPorts.MissingTargetPath(key))}\"));");
            sb.AppendLine($"        return DomainResult<{fieldType}>.Success(row.{propertyName}{(!field.IsOptional && fieldType != "string" && fieldType != "byte[]" && !fieldType.Contains("DateTime") ? "!" : "")});");
            sb.AppendLine("    }");
        }
        foreach (var policy in inMemoryPolicies.OrderBy(p => p, StringComparer.Ordinal)) {
            var keyParameters = CrossDomainPorts.MethodParameters(key, []);
            var declarations = string.Join(", ", keyParameters.Select(p =>
                $"{ContractTypeName(p.TypeName, owner)} {Escape(p.Name)}")
                .Append("CancellationToken ct = default"));
            var predicate = string.Join(" && ", key.KeyFields.Select(keyField =>
                $"x.{Escape(DomainTypeMapping.ToPascalCase(keyField.Name))} == {Escape(keyField.Name)}"));
            sb.AppendLine();
            sb.AppendLine($"    public async Task<DomainResult<bool>> {Escape(CrossDomainPorts.PolicyAsyncMethodName(policy))}({declarations})");
            sb.AppendLine("    {");
            EmitKeyGuard("DomainResult<bool>");
            sb.AppendLine($"        var __cacheKey = CrossDomainReadCache.CacheKey(\"{EscapeString(entry.InterfaceName + ".Row")}\", {keyArgumentList});");
            sb.AppendLine($"        if (!CrossDomainReadCache.TryGet<{entityType}>(__cacheKey, out var row))");
            sb.AppendLine("        {");
            sb.AppendLine("            using var db = _dbContextFactory();");
            sb.AppendLine("            PolyRuntimeStorage.JoinAmbientTransaction(db);");
            sb.AppendLine($"            var __loaded = await db.Set<{entityType}>()");
            sb.AppendLine("                .AsNoTracking()");
            sb.AppendLine($"                .SingleOrDefaultAsync(x => {predicate}, ct)");
            sb.AppendLine("                .ConfigureAwait(false);");
            sb.AppendLine("            CrossDomainReadCache.Set(__cacheKey, __loaded);");
            sb.AppendLine("            row = __loaded;");
            sb.AppendLine("        }");
            sb.AppendLine("        if (row is null)");
            sb.AppendLine($"            return DomainResult<bool>.Failure(DomainFailure.MissingTarget(\"{EscapeString(surface.Entity)} not found.\", \"{EscapeString(CrossDomainPorts.MissingTargetPath(key))}\"));");
            sb.AppendLine($"        return DomainResult<bool>.Success(row.{Escape(policy)}());");
            sb.AppendLine("    }");
        }
        foreach (var policy in queryPolicies) {
            var keyParameters = CrossDomainPorts.MethodParameters(key, []);
            var declarations = string.Join(", ", keyParameters.Select(p =>
                $"{ContractTypeName(p.TypeName, owner)} {Escape(p.Name)}")
                .Append("CancellationToken ct = default"));
            var arguments = string.Join(", ", keyParameters.Select(p => Escape(p.Name)).Append("ct"));
            var queryName = Escape(DomainTypeMapping.ToPascalCase(policy)
                + (key.KeyFields.Count == 1 ? "Async" : "ByKeyAsync"));
            sb.AppendLine();
            sb.AppendLine($"    public async Task<DomainResult<bool>> {Escape(CrossDomainPorts.PolicyAsyncMethodName(policy))}({declarations})");
            sb.AppendLine("    {");
            EmitKeyGuard("DomainResult<bool>");
            sb.AppendLine($"        var __cacheKey = CrossDomainReadCache.CacheKey(\"{EscapeString(entry.InterfaceName + ".Policy." + policy)}\", {keyArgumentList});");
            sb.AppendLine("        if (CrossDomainReadCache.TryGet<DomainResult<bool>>(__cacheKey, out var __cached))");
            sb.AppendLine("            return __cached!;");
            sb.AppendLine("        using var db = _dbContextFactory();");
            sb.AppendLine("        PolyRuntimeStorage.JoinAmbientTransaction(db);");
            sb.AppendLine("        var queries = _queriesFactory(db);");
            sb.AppendLine($"        var __result = await queries.{queryName}({arguments}).ConfigureAwait(false);");
            sb.AppendLine("        CrossDomainReadCache.Set(__cacheKey, __result);");
            sb.AppendLine("        return __result;");
            sb.AppendLine("    }");
        }
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static Dictionary<(string OwnerName, string Name, string PayloadType), string> EventDispatcherNames(
        IReadOnlyList<EventBindingEntry> eventBindings) {
        var keys = eventBindings
            .Select(item => (item.OwnerName, item.Endpoint.Name, item.PayloadType))
            .Distinct()
            .OrderBy(key => key.OwnerName, StringComparer.Ordinal)
            .ThenBy(key => key.Name, StringComparer.Ordinal)
            .ThenBy(key => key.PayloadType, StringComparer.Ordinal)
            .ToList();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new Dictionary<(string, string, string), string>();
        foreach (var key in keys) {
            var stripped = key.Name.Length > key.OwnerName.Length
                && key.Name.StartsWith(key.OwnerName, StringComparison.Ordinal)
                && char.IsUpper(key.Name[key.OwnerName.Length])
                ? $"{Escape(key.Name)}EventDispatcher"
                : null;
            var baseName = stripped ?? $"{Escape(key.OwnerName)}{Escape(key.Name)}EventDispatcher";
            var name = baseName;
            for (var suffix = 2; !used.Add(name); suffix++)
                name = $"{baseName}{suffix}";
            result[key] = name;
        }
        return result;
    }

    private static void EmitHostIntegration(
        StringBuilder sb,
        IReadOnlyList<DomainEntry> domains,
        IReadOnlyDictionary<string, ImportedContract> surfaces,
        IReadOnlyList<EventBindingEntry> eventBindings,
        IReadOnlySet<CrossDomainAccessPlan.AccessMemberReference> referencedAccess) {
        var accessAdapters = BuildAccessAdapters(domains, surfaces, referencedAccess);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        if (accessAdapters.Any(adapter => adapter.Surface.Fields.Count > 0))
            sb.AppendLine("using System.Linq;");
        if (accessAdapters.Count > 0)
            sb.AppendLine("using System.Threading;");
        if (accessAdapters.Count > 0)
            sb.AppendLine("using System.Threading.Tasks;");
        if (accessAdapters.Count > 0
            || eventBindings.Any(item => item.Consumer.HasHandlers && item.SubscriberPlan is { IsStateless: false }))
            sb.AppendLine("using Microsoft.EntityFrameworkCore;");
        sb.AppendLine("using Poly.Runtime;");
        sb.AppendLine("using Poly.Generated.Contracts;");
        foreach (var owner in IntegrationOwnerUsings(eventBindings))
            sb.AppendLine($"using Poly.Generated.{Escape(owner)};");
        sb.AppendLine();
        sb.AppendLine("namespace Poly.Generated.Host;");
        sb.AppendLine();
        EmitContractResultsHelper(sb);
        sb.AppendLine();

        foreach (var adapter in accessAdapters)
            EmitAccessAdapter(sb, adapter);

        foreach (var item in eventBindings) {
            EmitEventHandlerTargetClass(sb, item);
        }

        var dispatcherNames = EventDispatcherNames(eventBindings);
        foreach (var group in eventBindings
            .GroupBy(item => (item.OwnerName, item.Endpoint.Name, item.PayloadType))
            .OrderBy(group => group.Key.OwnerName, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Name, StringComparer.Ordinal)) {
            EmitEventDispatcherDomainBridge(sb, dispatcherNames[group.Key], group.Key.OwnerName,
                group.Key.Name, group.Key.PayloadType, group.ToList());
        }
    }

    private static string OperationFailureTypeWithOwner(ContractEndpoint endpoint, string owner) =>
        endpoint.ResultType is null
            ? "ContractCallResult"
            : $"ContractCallResult<{MapType(endpoint.ResultType.TypeName, owner)}>";

    private static void EmitContractResultsHelper(StringBuilder sb) {
        sb.AppendLine("internal static class WorkspaceContractResults");
        sb.AppendLine("{");
        sb.AppendLine("    public static ContractCallResult FromDomainResult(IDomainResult result)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(result);");
        sb.AppendLine("        if (result.IsSuccess)");
        sb.AppendLine("            return ContractCallResult.Success();");
        sb.AppendLine("        return ContractCallResult.Failure(");
        sb.AppendLine("            result.ErrorMessage ?? result.Error?.Message ?? \"Domain operation failed.\",");
        sb.AppendLine("            result.Error?.Kind ?? DomainFailureKind.Constraint,");
        sb.AppendLine("            result.Error?.ElementPath,");
        sb.AppendLine("            result.Error?.Guard);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static ContractCallResult<T> FromDomainResult<T>(DomainResult<T> result)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(result);");
        sb.AppendLine("        if (result.IsSuccess)");
        sb.AppendLine("            return ContractCallResult<T>.Success(result.Value);");
        sb.AppendLine("        return ContractCallResult<T>.Failure(");
        sb.AppendLine("            result.ErrorMessage ?? result.Error?.Message ?? \"Domain operation failed.\",");
        sb.AppendLine("            result.Error?.Kind ?? DomainFailureKind.Constraint,");
        sb.AppendLine("            result.Error?.ElementPath,");
        sb.AppendLine("            result.Error?.Guard);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static DomainResult ToDomainResult(ContractCallResult result)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(result);");
        sb.AppendLine("        if (result.Succeeded)");
        sb.AppendLine("            return DomainResult.Success();");
        sb.AppendLine("        return DomainResult.Failure(");
        sb.AppendLine("            ToDomainFailure(result.ErrorMessage, result.ErrorKind, result.ElementPath, result.Guard));");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static DomainResult<T> ToDomainResult<T>(ContractCallResult<T> result)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(result);");
        sb.AppendLine("        if (result.Succeeded)");
        sb.AppendLine("            return DomainResult<T>.Success(result.Value!);");
        sb.AppendLine("        return DomainResult<T>.Failure(");
        sb.AppendLine("            ToDomainFailure(result.ErrorMessage, result.ErrorKind, result.ElementPath, result.Guard));");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    private static DomainFailure ToDomainFailure(");
        sb.AppendLine("        string? message, DomainFailureKind? kind, string? elementPath, string? guard)");
        sb.AppendLine("    {");
        sb.AppendLine("        var text = message ?? \"Contract operation failed.\";");
        sb.AppendLine("        return kind switch");
        sb.AppendLine("        {");
        foreach (var kind in Enum.GetValues<Poly.DomainModeling.Lowering.FailureKind>()) {
            var name = kind.ToString();
            sb.AppendLine($"            DomainFailureKind.{name} => DomainFailure.{name}(text, elementPath, guard),");
        }
        sb.AppendLine("            _ => DomainFailure.Constraint(text, elementPath, guard),");
        sb.AppendLine("        };");
        sb.AppendLine("    }");
        sb.AppendLine("}");
    }

    private static void EmitEventHandlerTargetClass(StringBuilder sb, EventBindingEntry item) {
        var payload = item.PayloadType;
        var className = $"{Escape(item.Consumer.Domain.Name)}{Escape(item.Binding.Name)}EventHandler";
        var domainInterface = $"global::{Escape(item.ProducerNamespace)}.I{Escape(item.Endpoint.Name)}Handler";
        sb.AppendLine($"public sealed class {className} : {domainInterface}");
        sb.AppendLine("{");
        var hasTargetAction = item.TargetEntity is not null && item.TargetAction is not null
            && item.SubscriberPlan is not null
            && item.TargetAction.Parameters.Count == 1
            && string.Equals(item.TargetAction.Parameters[0].Type.TypeName, item.Endpoint.PayloadType.TypeName, StringComparison.Ordinal);
        if (hasTargetAction) {
            var plan = item.SubscriberPlan!;
            var dbContextType = $"global::{Escape(item.Consumer.Domain.Name)}.{Escape(item.Consumer.Domain.Name)}DbContext";
            var actionsType = $"global::{Escape(item.Consumer.Domain.Name)}.{Escape(item.TargetEntity!.Name)}Actions";
            var isStateless = plan.IsStateless;
            var internalType = $"global::Poly.Generated.Internal.{InternalEventFacts.InternalEventTypeName(item.Consumer.Domain, item.Binding)}";
            var actionMethodName = DomainTypeMapping.ToPascalCase(item.TargetAction!.Name);
            var missingMessage = $"Consumer domain '{item.Consumer.Domain.Name}' has no generated persistence action handler for '{item.TargetEntity!.Name}.{item.TargetAction!.Name}'.";
            if (item.Consumer.HasHandlers && !isStateless) {
                var deps = HandlerDependencies(item.Consumer, $"{item.TargetEntity!.Name}Actions");
                string DepDeclaration(HandlerDependency dep) =>
                    $"{dep.CSharpType}{(dep.IsOptional ? "?" : "")} {Escape(dep.ParameterName)}{(dep.IsOptional ? " = null" : "")}";
                string DepArgument(HandlerDependency dep) =>
                    $"{Escape(dep.ParameterName)}: {Escape(dep.ParameterName)}";
                var dependencyParameters = deps.Count == 0
                    ? ""
                    : ", " + string.Join(", ", deps.Select(DepDeclaration));
                var factoryArguments = string.Join(", ", new[] { "db" }.Concat(deps.Select(DepArgument)));
                sb.AppendLine($"    private readonly Func<{dbContextType}> _dbContextFactory;");
                sb.AppendLine($"    private readonly Func<{dbContextType}, {actionsType}> _actionsFactory;");
                sb.AppendLine();
                sb.AppendLine($"    public {className}(Func<{dbContextType}> dbContextFactory{dependencyParameters})");
                sb.AppendLine($"        : this(dbContextFactory, db => new {actionsType}({factoryArguments}))");
                sb.AppendLine("    {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(dbContextFactory);");
                sb.AppendLine("    }");
                sb.AppendLine();
                sb.AppendLine($"    public {className}(global::Microsoft.EntityFrameworkCore.DbContextOptions<{dbContextType}> options{dependencyParameters})");
                sb.AppendLine($"        : this(options, db => new {actionsType}({factoryArguments}))");
                sb.AppendLine("    {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(options);");
                sb.AppendLine("    }");
                sb.AppendLine();
                sb.AppendLine($"    public {className}(Func<{dbContextType}> dbContextFactory, Func<{dbContextType}, {actionsType}> actionsFactory)");
                sb.AppendLine("    {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(dbContextFactory);");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(actionsFactory);");
                sb.AppendLine("        _dbContextFactory = dbContextFactory;");
                sb.AppendLine("        _actionsFactory = actionsFactory;");
                sb.AppendLine("    }");
                sb.AppendLine();
                sb.AppendLine($"    public {className}(global::Microsoft.EntityFrameworkCore.DbContextOptions<{dbContextType}> options, Func<{dbContextType}, {actionsType}> actionsFactory)");
                sb.AppendLine($"        : this(() => new {dbContextType}(options), actionsFactory)");
                sb.AppendLine("    {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(options);");
                sb.AppendLine("    }");
                sb.AppendLine();
            }

            string EnvelopeFieldValue(ContractEventPayloadField field) {
                var sourceMember = Escape(ContractValueShape.PropertyName(field.SourceMemberName));
                var value = $"envelope.Payload.{sourceMember}";
                return NormalizeTemporalValue(item.Consumer.Domain, field.TypeName, value);
            }

            string ParameterFieldValue(ContractEventPayloadField field) {
                var property = item.PayloadProperties.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, ContractValueShape.PropertyName(field.SourceMemberName), StringComparison.Ordinal))
                    ?? item.PayloadProperties.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, ContractValueShape.PropertyName(field.DomainName), StringComparison.Ordinal));
                return property is null ? "default!" : PayloadAssignmentValue(property, item.Consumer.Domain);
            }

            string EmitInternalEventArgument(StringBuilder body, string indent, Func<ContractEventPayloadField, string> valueFor) {
                if (plan.Fields.Count == 0)
                    return "default!";
                body.AppendLine($"{indent}var __internalEvent = new {internalType}");
                body.AppendLine($"{indent}{{");
                foreach (var field in plan.Fields)
                    body.AppendLine($"{indent}    {Escape(field.MemberName)} = {valueFor(field)},");
                body.AppendLine($"{indent}}};");
                return "__internalEvent";
            }

            void EmitTransactionJoin(StringBuilder body) {
                if (SupportsSharedTransactionJoin(item.Consumer)) {
                    body.AppendLine("        if (Poly.Runtime.WorkspaceTransactionScope.CurrentTransaction is { } tx");
                    body.AppendLine("            && db.Database.CurrentTransaction is null)");
                    body.AppendLine("        {");
                    body.AppendLine("            if (ReferenceEquals(db.Database.GetDbConnection(), tx.Connection))");
                    body.AppendLine("            {");
                    body.AppendLine("                db.Database.UseTransaction(tx);");
                    body.AppendLine("            }");
                    body.AppendLine("            else if (db.CanJoinSharedTransaction(tx))");
                    body.AppendLine("            {");
                    body.AppendLine("                db.Database.SetDbConnection(tx.Connection!, false);");
                    body.AppendLine("                db.Database.UseTransaction(tx);");
                    body.AppendLine("            }");
                    body.AppendLine("        }");
                }
                else {
                    body.AppendLine("        if (Poly.Runtime.WorkspaceTransactionScope.CurrentTransaction is { } tx");
                    body.AppendLine("            && db.Database.CurrentTransaction is null");
                    body.AppendLine("            && ReferenceEquals(db.Database.GetDbConnection(), tx.Connection))");
                    body.AppendLine("        {");
                    body.AppendLine("            db.Database.UseTransaction(tx);");
                    body.AppendLine("        }");
                }
            }

            void EmitAggregateHandleAsync(bool isAsync, Action<StringBuilder> writeBody) {
                sb.AppendLine("    [global::System.Diagnostics.CodeAnalysis.SuppressMessage(\"Style\", \"IDE0060:Remove unused parameter\", Justification = \"Generated aggregate event-handler signature implements the domain contract interface.\")]");
                sb.Append(isAsync
                    ? "    public async global::System.Threading.Tasks.Task<DomainResult> HandleAsync(string aggregateId, long version"
                    : "    public global::System.Threading.Tasks.Task<DomainResult> HandleAsync(string aggregateId, long version");
                foreach (var property in item.PayloadProperties)
                    sb.Append($", {PayloadMemberType(property, item.OwnerName)} {Escape(DomainTypeMapping.ToCamelCase(property.Name))}");
                sb.AppendLine(", global::System.Threading.CancellationToken ct = default)");
                sb.AppendLine("    {");
                writeBody(sb);
                sb.AppendLine("    }");
                sb.AppendLine();
            }

            sb.Append($"    public DomainResult Handle(string aggregateId, long version");
            foreach (var property in item.PayloadProperties)
                sb.Append($", {PayloadMemberType(property, item.OwnerName)} {Escape(DomainTypeMapping.ToCamelCase(property.Name))}");
            sb.AppendLine(")");
            sb.AppendLine("    {");
            if (!item.Consumer.HasHandlers) {
                sb.AppendLine($"        return WorkspaceContractResults.ToDomainResult(ContractCallResult.Failure(\"{EscapeString(missingMessage)}\", DomainFailureKind.MissingHandler));");
                sb.AppendLine("    }");
                sb.AppendLine();
                sb.AppendLine($"    public ContractCallResult Handle(EventEnvelope<{payload}> envelope)");
                sb.AppendLine("    {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(envelope);");
                sb.AppendLine($"        return ContractCallResult.Failure(\"{EscapeString(missingMessage)}\", DomainFailureKind.MissingHandler);");
                sb.AppendLine("    }");
                sb.AppendLine();
                EmitAggregateHandleAsync(false, b => b.AppendLine(
                    $"        return global::System.Threading.Tasks.Task.FromResult(WorkspaceContractResults.ToDomainResult(ContractCallResult.Failure(\"{EscapeString(missingMessage)}\", DomainFailureKind.MissingHandler)));"));
            }
            else if (isStateless) {
                var argument = EmitInternalEventArgument(sb, "        ", ParameterFieldValue);
                sb.AppendLine($"        return {actionsType}.__Event{actionMethodName}({argument});");
                sb.AppendLine("    }");
                sb.AppendLine();
                sb.AppendLine($"    public ContractCallResult Handle(EventEnvelope<{payload}> envelope)");
                sb.AppendLine("    {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(envelope);");
                var envelopeArgument = EmitInternalEventArgument(sb, "        ", EnvelopeFieldValue);
                sb.AppendLine($"        return WorkspaceContractResults.FromDomainResult({actionsType}.__Event{actionMethodName}({envelopeArgument}));");
                sb.AppendLine("    }");
                sb.AppendLine();
                EmitAggregateHandleAsync(false, b => {
                    var argument = EmitInternalEventArgument(b, "        ", ParameterFieldValue);
                    b.AppendLine($"        return global::System.Threading.Tasks.Task.FromResult({actionsType}.__Event{actionMethodName}({argument}));");
                });
            }
            else {
                var parameterArgument = EmitInternalEventArgument(sb, "        ", ParameterFieldValue);
                sb.AppendLine($"        return WorkspaceContractResults.ToDomainResult(HandleCore(aggregateId, {parameterArgument}));");
                sb.AppendLine("    }");
                sb.AppendLine();
                sb.AppendLine($"    public ContractCallResult Handle(EventEnvelope<{payload}> envelope)");
                sb.AppendLine("    {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(envelope);");
                var envelopeArgument = EmitInternalEventArgument(sb, "        ", EnvelopeFieldValue);
                sb.AppendLine($"        return HandleCore(envelope.AggregateId, {envelopeArgument});");
                sb.AppendLine("    }");
                sb.AppendLine();
                sb.AppendLine($"    public async global::System.Threading.Tasks.Task<ContractCallResult> HandleAsync(EventEnvelope<{payload}> envelope, global::System.Threading.CancellationToken ct = default)");
                sb.AppendLine("    {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(envelope);");
                var asyncArgument = EmitInternalEventArgument(sb, "        ", EnvelopeFieldValue);
                sb.AppendLine("        using var db = _dbContextFactory();");
                EmitTransactionJoin(sb);
                sb.AppendLine("        var actions = _actionsFactory(db);");
                sb.AppendLine($"        var result = await actions.__Event{actionMethodName}Async({asyncArgument}, envelope.AggregateId, ct).ConfigureAwait(false);");
                sb.AppendLine("        return WorkspaceContractResults.FromDomainResult(result);");
                sb.AppendLine("    }");
                sb.AppendLine();
                EmitAggregateHandleAsync(true, b => {
                    var parameterArgument = EmitInternalEventArgument(b, "        ", ParameterFieldValue);
                    b.AppendLine("        using var db = _dbContextFactory();");
                    EmitTransactionJoin(b);
                    b.AppendLine("        var actions = _actionsFactory(db);");
                    b.AppendLine($"        return await actions.__Event{actionMethodName}Async({parameterArgument}, aggregateId, ct).ConfigureAwait(false);");
                });
                sb.AppendLine($"    private ContractCallResult HandleCore(string aggregateId, {internalType} payload)");
                sb.AppendLine("    {");
                sb.AppendLine("        using var db = _dbContextFactory();");
                EmitTransactionJoin(sb);
                sb.AppendLine("        var actions = _actionsFactory(db);");
                sb.AppendLine($"        var result = actions.__Event{actionMethodName}(payload, aggregateId);");
                sb.AppendLine("        return WorkspaceContractResults.FromDomainResult(result);");
                sb.AppendLine("    }");
            }
        }
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static bool SupportsSharedTransactionJoin(DomainEntry entry) {
        if (!Poly.DomainModeling.Lowering.DomainAccess.WorkspaceDomainApi(entry.Domain))
            return false;
        var vendor = entry.Analysis?.GetMetadata<StorageMappingMetadata>(entry.Domain)?.Storage.Dialect.Name;
        return vendor is "sqlite" or "sqlserver";
    }

    private static string EscapeString(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static void EmitEventDispatcherDomainBridge(
        StringBuilder sb, string dispatcherName, string owner, string endpointName, string payloadType,
        IReadOnlyList<EventBindingEntry> handlers) {
        var first = handlers[0];
        var domainInterface = $"global::{Escape(first.ProducerNamespace)}.I{Escape(first.Endpoint.Name)}Handler";
        sb.AppendLine($"public sealed partial class {dispatcherName} : {domainInterface}");
        sb.AppendLine("{");
        sb.Append("    public DomainResult Handle(string aggregateId, long version");
        foreach (var property in first.PayloadProperties)
            sb.Append($", {PayloadMemberType(property, first.OwnerName)} {Escape(DomainTypeMapping.ToCamelCase(property.Name))}");
        sb.AppendLine(")");
        sb.AppendLine("    {");
        sb.AppendLine($"        var payload = new {payloadType}");
        sb.AppendLine("        {");
        foreach (var property in first.PayloadProperties)
            sb.AppendLine($"            {Escape(property.Name)} = {PayloadAssignmentValue(property, first.Consumer.Domain)},");
        sb.AppendLine("        };");
        var entityName = first.Endpoint.ObservableEntity ?? first.Endpoint.TargetEntity ?? "";
        sb.AppendLine($"        var __idempotencyKey = KeyCodec.Canonical(\"{first.ProducerDomainId}\", \"{first.Endpoint.Name}\", \"{entityName}\", aggregateId, version);");
        sb.AppendLine($"        var envelope = new EventEnvelope<{payloadType}>(");
        sb.AppendLine("            __idempotencyKey,");
        sb.AppendLine($"            \"{first.ProducerDomainId}\",");
        sb.AppendLine($"            \"{first.Endpoint.Name}\",");
        sb.AppendLine("            __idempotencyKey,");
        sb.AppendLine("            payload,");
        sb.AppendLine("            aggregateId);");
        sb.AppendLine("        return WorkspaceContractResults.ToDomainResult(Dispatch(envelope));");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.Append("    public async global::System.Threading.Tasks.Task<DomainResult> HandleAsync(string aggregateId, long version");
        foreach (var property in first.PayloadProperties)
            sb.Append($", {PayloadMemberType(property, first.OwnerName)} {Escape(DomainTypeMapping.ToCamelCase(property.Name))}");
        sb.AppendLine(", global::System.Threading.CancellationToken ct = default)");
        sb.AppendLine("    {");
        sb.AppendLine($"        var payload = new {payloadType}");
        sb.AppendLine("        {");
        foreach (var property in first.PayloadProperties)
            sb.AppendLine($"            {Escape(property.Name)} = {PayloadAssignmentValue(property, first.Consumer.Domain)},");
        sb.AppendLine("        };");
        sb.AppendLine($"        var __idempotencyKey = KeyCodec.Canonical(\"{first.ProducerDomainId}\", \"{first.Endpoint.Name}\", \"{entityName}\", aggregateId, version);");
        sb.AppendLine($"        var envelope = new EventEnvelope<{payloadType}>(");
        sb.AppendLine("            __idempotencyKey,");
        sb.AppendLine($"            \"{first.ProducerDomainId}\",");
        sb.AppendLine($"            \"{first.Endpoint.Name}\",");
        sb.AppendLine("            __idempotencyKey,");
        sb.AppendLine("            payload,");
        sb.AppendLine("            aggregateId);");
        sb.AppendLine("        return WorkspaceContractResults.ToDomainResult(await DispatchAsync(envelope, ct).ConfigureAwait(false));");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static (Entity Entity, IReadOnlyList<Action> Actions)? FindActionVariants(Domain domain, string actionName) {
        foreach (var entity in domain.Types.OfType<Entity>().OrderBy(candidate => candidate.Name, StringComparer.Ordinal)) {
            var actions = new List<Action>();
            actions.AddRange(entity.Actions.Where(candidate =>
                string.Equals(candidate.Name, actionName, StringComparison.Ordinal)));
            foreach (var stage in entity.Stages)
                actions.AddRange(stage.Actions.Where(candidate =>
                    string.Equals(candidate.Name, actionName, StringComparison.Ordinal)));
            if (actions.Count > 0)
                return (entity, actions);
        }
        return null;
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

    private static string PayloadMemberType(ContractValueMember member, string owner) =>
        MapType(member.TypeName, owner) + (member.IsEnum ? "?" : "");

    /// <summary>
    /// A payload field copied at the Host bridge is normalized to its UTC instant (#1644), the same
    /// clock semantics the domain store and action guards use.
    /// </summary>
    private static string PayloadAssignmentValue(ContractValueMember member, Domain domain) {
        var parameter = Escape(DomainTypeMapping.ToCamelCase(member.Name));
        return NormalizeTemporalValue(domain, member.TypeName, parameter);
    }

    /// <summary>
    /// #1657: recursively normalizes DateTime leaves through nested value and contract records with
    /// the shared shape walker, so a payload copied at the Host bridge carries UTC instants at every depth.
    /// </summary>
    private static string NormalizeTemporalValue(Domain domain, string typeName, string expression) {
        if (DateTimeShapeWalker.IsDateTimeType(typeName))
            return $"DateTimeInstant.ToUtc({expression})";
        var paths = DateTimeShapeWalker.DateTimePaths(domain, typeName);
        return paths.Count == 0 ? expression : NormalizeTemporalRecord(paths, expression);
    }

    private static string NormalizeTemporalRecord(IReadOnlyList<IReadOnlyList<string>> paths, string target) {
        var assignments = new List<string>();
        foreach (var group in paths.GroupBy(path => path[0], StringComparer.Ordinal)) {
            var member = Escape(ContractValueShape.PropertyName(group.Key));
            var memberAccess = $"{target}.{member}";
            string assigned;
            if (group.Any(path => path.Count == 1))
                assigned = $"DateTimeInstant.ToUtc({memberAccess})";
            else
                assigned = NormalizeTemporalRecord(
                    group.Select(path => (IReadOnlyList<string>)path.Skip(1).ToList()).ToList(), memberAccess);
            assignments.Add($"{member} = {assigned}");
        }
        return $"{target} with {{ {string.Join(", ", assignments)} }}";
    }

    private static string MapType(string typeName, string owner) =>
        ContractValueShape.IsBuiltInClrType(typeName)
            ? ContractValueShape.ClrTypeName(typeName)
            : Escape(ContractValueShape.ClrTypeName(typeName));

    private static string OperationParameterName(ContractEndpoint endpoint) =>
        Escape(endpoint.ParameterName ?? "request");

    private static string OwnerNamespace(string name) =>
        name.Length == 0 ? "Unknown" : name;

    private static string MethodName(string name) => Escape(name);

    private static string Escape(string identifier) {
        if (identifier.Length == 0)
            return "_";
        var sb = new StringBuilder();
        foreach (var ch in identifier)
            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        var value = sb.ToString();
        if (char.IsDigit(value[0]))
            value = "_" + value;
        if (Keywords.Contains(value))
            value = "@" + value;
        return value;
    }

    private sealed record OutboxSnapshotField(
        string Name,
        string DomainTypeName,
        bool IsEnum,
        bool IsRequired,
        string SnapshotTypeReference,
        string? MirrorEnumTypeName);

    private sealed record OutboxEventPlan(
        ContractEventDeclaration Declaration,
        string MethodName,
        string PayloadTypeName,
        string PayloadAlias);

    private sealed record OutboxSnapshotPlan(
        Entity Entity,
        string SnapshotTypeName,
        IReadOnlyList<OutboxSnapshotField> Fields,
        IReadOnlyList<OutboxEventPlan> Events);

    private sealed record OutboxDomainPlan(
        DomainEntry Entry,
        string Namespace,
        string ClassName,
        string PayloadOwnerNamespace,
        IReadOnlyList<OutboxSnapshotPlan> Snapshots,
        IReadOnlyList<(string Alias, string PayloadTypeName)> PayloadAliases,
        IReadOnlyList<(string Name, IReadOnlyList<string> Members)> MirrorEnums);

    private static List<OutboxDomainPlan> BuildOutboxPlans(
        IReadOnlyList<DomainEntry> domains,
        IReadOnlyDictionary<string, ImportedContract> surfaces,
        IReadOnlyDictionary<string, ImportedContract> domainSurfaces) {
        var producerDomains = new List<(DomainEntry Entry, ImportedContract Surface, List<ContractEventDeclaration> Events)>();
        foreach (var entry in domains) {
            if (!domainSurfaces.TryGetValue(entry.Domain.Name, out var ownSurface))
                continue;
            var exportedTypes = ownSurface.Types.Select(type => type.Name).ToHashSet(StringComparer.Ordinal);
            var events = entry.Domain.ContractEvents
                .Where(declaration => ContractEventDeclaration.Resolve(entry.Domain, declaration) is not null
                    && exportedTypes.Contains(declaration.PayloadTypeName))
                .OrderBy(declaration => declaration.Name, StringComparer.Ordinal)
                .ToList();
            if (events.Count > 0)
                producerDomains.Add((entry, ownSurface, events));
        }
        var baseNameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, _, events) in producerDomains) {
            foreach (var entityName in events.Select(declaration => declaration.EntityName).Distinct(StringComparer.Ordinal)) {
                var baseName = $"{Escape(entityName)}OutboxSnapshot";
                baseNameCounts[baseName] = baseNameCounts.GetValueOrDefault(baseName) + 1;
            }
        }
        var usedSnapshotNames = new HashSet<string>(StringComparer.Ordinal);
        var usedMirrorNames = new HashSet<string>(StringComparer.Ordinal);
        var plans = new List<OutboxDomainPlan>();
        foreach (var (entry, ownSurface, events) in producerDomains) {
            var payloadOwnerNamespace = OwnerNamespace(ownSurface.Name);
            var enumExports = new Dictionary<string, string>(StringComparer.Ordinal);
            void AddEnumSurface(ImportedContract surface) {
                var ns = $"global::Poly.Generated.{Escape(OwnerNamespace(surface.Name))}";
                foreach (var enumType in surface.Enums) {
                    if (!enumExports.ContainsKey(enumType.Name))
                        enumExports[enumType.Name] = $"{ns}.{Escape(enumType.Name)}";
                }
            }
            if (ownSurface is not null)
                AddEnumSurface(ownSurface);
            foreach (var contract in entry.Domain.ImportedContracts.OrderBy(c => c.Name, StringComparer.Ordinal)) {
                if (surfaces.TryGetValue(contract.Name, out var importedSurface))
                    AddEnumSurface(importedSurface);
            }
            var mirrorEnums = new List<(string Name, IReadOnlyList<string> Members)>();
            var mirrorByEnum = new Dictionary<string, string>(StringComparer.Ordinal);
            string ResolveMirrorEnum(string enumName) {
                if (mirrorByEnum.TryGetValue(enumName, out var existing))
                    return existing;
                var enumType = entry.Domain.Types.OfType<EnumType>().FirstOrDefault(type =>
                        string.Equals(type.Name, enumName, StringComparison.Ordinal))
                    ?? entry.Domain.ImportedContracts.SelectMany(contract => contract.Enums)
                        .FirstOrDefault(type => string.Equals(type.Name, enumName, StringComparison.Ordinal));
                var baseName = $"{Escape(payloadOwnerNamespace)}{Escape(enumName)}OutboxEnum";
                var mirrorName = baseName;
                for (var suffix = 2; !usedMirrorNames.Add(mirrorName); suffix++)
                    mirrorName = baseName + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                mirrorByEnum[enumName] = mirrorName;
                mirrorEnums.Add((mirrorName, enumType?.MemberNames ?? []));
                return mirrorName;
            }

            var payloadAliases = new List<(string Alias, string PayloadTypeName)>();
            var payloadAliasByType = new Dictionary<string, string>(StringComparer.Ordinal);
            var usedAliases = new HashSet<string>(StringComparer.Ordinal);
            string PayloadAlias(string payloadTypeName) {
                if (payloadAliasByType.TryGetValue(payloadTypeName, out var existing))
                    return existing;
                var baseAlias = $"{Escape(payloadTypeName)}OutboxContract";
                var alias = baseAlias;
                for (var suffix = 2; !usedAliases.Add(alias); suffix++)
                    alias = baseAlias + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                payloadAliasByType[payloadTypeName] = alias;
                payloadAliases.Add((alias, payloadTypeName));
                return alias;
            }

            var snapshots = new List<OutboxSnapshotPlan>();
            foreach (var entityGroup in events.GroupBy(declaration => declaration.EntityName)
                .OrderBy(group => group.Key, StringComparer.Ordinal)) {
                var entity = entry.Domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, entityGroup.Key, StringComparison.Ordinal));
                if (entity is null)
                    continue;
                var baseName = $"{Escape(entity.Name)}OutboxSnapshot";
                var snapshotBase = baseNameCounts[baseName] > 1
                    ? $"{Escape(payloadOwnerNamespace)}{baseName}"
                    : baseName;
                var snapshotTypeName = snapshotBase;
                for (var suffix = 2; !usedSnapshotNames.Add(snapshotTypeName); suffix++)
                    snapshotTypeName = snapshotBase + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var fields = BuildSnapshotFields(entry, entity, enumExports, ResolveMirrorEnum);
                var entityEvents = entityGroup
                    .OrderBy(declaration => declaration.Name, StringComparer.Ordinal)
                    .Select(declaration => new OutboxEventPlan(
                        declaration,
                        Escape($"Create{declaration.Name}Record"),
                        declaration.PayloadTypeName,
                        PayloadAlias(declaration.PayloadTypeName)))
                    .ToList();
                snapshots.Add(new OutboxSnapshotPlan(entity, snapshotTypeName, fields, entityEvents));
            }
            if (snapshots.Count == 0)
                continue;
            var ns = CSharpEmit.CSharpNamespace(entry.Domain);
            var className = $"{Escape(entry.Domain.Name)}Outbox";
            plans.Add(new OutboxDomainPlan(
                entry, ns, className, payloadOwnerNamespace, snapshots, payloadAliases, mirrorEnums));
        }
        return plans;
    }

    private static IReadOnlyList<OutboxSnapshotField> BuildSnapshotFields(
        DomainEntry entry,
        Entity entity,
        IReadOnlyDictionary<string, string> enumExports,
        Func<string, string> resolveMirrorEnum) {
        var fields = new List<OutboxSnapshotField>();
        var storage = entry.Analysis?.GetMetadata<StorageMappingMetadata>(entry.Domain)?.Storage;
        var store = storage?.Entities.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, entity.Name, StringComparison.Ordinal));
        if (store is not null) {
            foreach (var column in store.Columns) {
                var property = column.Source;
                fields.Add(SnapshotField(
                    property,
                    column.IsEnum,
                    column.IsRequired,
                    enumExports,
                    resolveMirrorEnum));
            }
            return fields;
        }
        var entityNames = entry.Domain.Types.OfType<Entity>()
            .Select(candidate => candidate.Name).ToHashSet(StringComparer.Ordinal);
        var valueTypeNames = entry.Domain.Types.OfType<Poly.DomainModeling.Ontology.ValueType>()
            .Select(candidate => candidate.Name).ToHashSet(StringComparer.Ordinal);
        var enumNames = entry.Domain.Types.OfType<EnumType>().Select(candidate => candidate.Name)
            .Concat(entry.Domain.ImportedContracts.SelectMany(contract => contract.Enums).Select(candidate => candidate.Name))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var property in DirectRelationshipFacts.GetProperties(entry.Domain, entity, entry.Analysis)) {
            var domainType = property.Type.TypeName;
            if (entityNames.Contains(domainType) || valueTypeNames.Contains(domainType))
                continue;
            fields.Add(SnapshotField(
                property,
                enumNames.Contains(domainType),
                !property.Constraints.Any(constraint => constraint is OptionalConstraint),
                enumExports,
                resolveMirrorEnum));
        }
        return fields;
    }

    private static OutboxSnapshotField SnapshotField(
        Property property,
        bool isEnum,
        bool isRequired,
        IReadOnlyDictionary<string, string> enumExports,
        Func<string, string> resolveMirrorEnum) {
        var name = Escape(ContractValueShape.PropertyName(property.Name));
        var domainType = property.Type.TypeName;
        string? mirrorEnumName = null;
        string typeReference;
        if (isEnum) {
            if (enumExports.TryGetValue(domainType, out var exported)) {
                typeReference = exported;
            }
            else {
                mirrorEnumName = resolveMirrorEnum(domainType);
                typeReference = $"global::Poly.Generated.Internal.{Escape(mirrorEnumName)}";
            }
            if (!isRequired)
                typeReference += "?";
        }
        else {
            typeReference = ContractValueShape.ClrTypeName(domainType);
            if (!isRequired)
                typeReference += "?";
        }
        return new OutboxSnapshotField(name, domainType, isEnum, isRequired, typeReference, mirrorEnumName);
    }

    private static string? EmitOutboxSnapshots(IReadOnlyList<OutboxDomainPlan> plans) {
        var snapshots = plans.SelectMany(plan => plan.Snapshots)
            .OrderBy(snapshot => snapshot.SnapshotTypeName, StringComparer.Ordinal)
            .ToList();
        if (snapshots.Count == 0)
            return null;
        var mirrors = plans.SelectMany(plan => plan.MirrorEnums)
            .OrderBy(mirror => mirror.Name, StringComparer.Ordinal)
            .ToList();
        var body = new StringBuilder();
        foreach (var mirror in mirrors) {
            body.AppendLine($"public enum {Escape(mirror.Name)}");
            body.AppendLine("{");
            for (var index = 0; index < mirror.Members.Count; index++)
                body.AppendLine($"    {Escape(mirror.Members[index])} = {index}{(index < mirror.Members.Count - 1 ? "," : "")}");
            body.AppendLine("}");
            body.AppendLine();
        }
        foreach (var snapshot in snapshots) {
            var parameters = string.Join(", ", snapshot.Fields.Select(field =>
                $"{field.SnapshotTypeReference} {field.Name}"));
            body.AppendLine($"public sealed record {snapshot.SnapshotTypeName}({parameters});");
            body.AppendLine();
        }
        var bodyText = body.ToString();
        var output = new StringBuilder();
        output.AppendLine("// <auto-generated/>");
        output.AppendLine();
        output.AppendLine("#nullable enable");
        output.AppendLine();
        if (UsesSystemContractType(bodyText))
            output.AppendLine("using System;");
        output.AppendLine();
        output.AppendLine("namespace Poly.Generated.Internal;");
        output.AppendLine();
        output.Append(bodyText);
        return output.ToString();
    }

    private static string EmitDomainOutbox(OutboxDomainPlan plan) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Text.Json;");
        sb.AppendLine("using TransactionalOutboxRecord = Poly.@Generated.Contracts.TransactionalOutboxRecord;");
        foreach (var snapshot in plan.Snapshots.OrderBy(item => item.SnapshotTypeName, StringComparer.Ordinal)) {
            sb.AppendLine(
                $"using {snapshot.SnapshotTypeName} = Poly.@Generated.Internal.{snapshot.SnapshotTypeName};");
        }
        foreach (var (mirrorName, _) in plan.MirrorEnums.OrderBy(item => item.Name, StringComparer.Ordinal)) {
            sb.AppendLine(
                $"using {Escape(mirrorName + "Contract")} = Poly.@Generated.Internal.{mirrorName};");
        }
        foreach (var (alias, payloadTypeName) in plan.PayloadAliases.OrderBy(item => item.Alias, StringComparer.Ordinal)) {
            sb.AppendLine(
                $"using {alias} = Poly.@Generated.{Escape(plan.PayloadOwnerNamespace)}.{Escape(payloadTypeName)};");
        }
        sb.AppendLine();
        sb.AppendLine($"namespace {plan.Namespace};");
        sb.AppendLine();
        sb.AppendLine($"public static class {plan.ClassName}");
        sb.AppendLine("{");
        sb.AppendLine("    private static readonly JsonSerializerOptions _outboxJsonOptions = new JsonSerializerOptions");
        sb.AppendLine("    {");
        sb.AppendLine("        WriteIndented = false,");
        sb.AppendLine("    };");
        foreach (var snapshot in plan.Snapshots.OrderBy(item => item.SnapshotTypeName, StringComparer.Ordinal)) {
            var entityType = Escape(snapshot.Entity.Name);
            foreach (var eventPlan in snapshot.Events) {
                sb.AppendLine();
                sb.AppendLine($"    public static TransactionalOutboxRecord {eventPlan.MethodName}(");
                sb.AppendLine("        string eventId,");
                sb.AppendLine("        string idempotencyKey,");
                sb.AppendLine("        string producerDomain,");
                sb.AppendLine("        string eventName,");
                sb.AppendLine($"        {entityType} entity,");
                sb.AppendLine($"        {eventPlan.PayloadAlias} payload,");
                sb.AppendLine("        string? aggregateId = null)");
                sb.AppendLine("    {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(eventId);");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(idempotencyKey);");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(producerDomain);");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(eventName);");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(entity);");
                sb.AppendLine($"        {snapshot.SnapshotTypeName} snapshot = new {snapshot.SnapshotTypeName}(");
                for (var index = 0; index < snapshot.Fields.Count; index++) {
                    var field = snapshot.Fields[index];
                    sb.AppendLine(
                        $"            {SnapshotArgument(field, snapshot.Entity)}{(index < snapshot.Fields.Count - 1 ? "," : "")}");
                }
                sb.AppendLine("        );");
                sb.AppendLine("        string snapshotJson = JsonSerializer.Serialize(snapshot, _outboxJsonOptions);");
                sb.AppendLine("        string payloadJson = JsonSerializer.Serialize(payload, _outboxJsonOptions);");
                sb.AppendLine("        return new TransactionalOutboxRecord(");
                sb.AppendLine("            eventId,");
                sb.AppendLine("            producerDomain,");
                sb.AppendLine("            eventName,");
                sb.AppendLine("            idempotencyKey,");
                sb.AppendLine($"            \"{EscapeString(eventPlan.PayloadTypeName)}\",");
                sb.AppendLine("            payloadJson,");
                sb.AppendLine($"            \"{EscapeString(snapshot.Entity.Name)}\",");
                sb.AppendLine($"            aggregateId ?? ({AggregateIdExpression(snapshot.Entity, plan.Entry.Domain, plan.Entry.Analysis)}),");
                sb.AppendLine("            snapshotJson);");
                sb.AppendLine("    }");
            }
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string SnapshotArgument(OutboxSnapshotField field, Entity entity) {
        var member = $"entity.{field.Name}";
        if (field.IsEnum && field.MirrorEnumTypeName is { } mirrorEnumName) {
            var mirror = Escape(mirrorEnumName + "Contract");
            return field.IsRequired ? $"({mirror}){member}" : $"({mirror}?){member}";
        }
        return member;
    }

    private static string AggregateIdExpression(Entity entity, Domain domain, INodeMetadataProvider? analysis) {
        var keyNames = entity.KeyProperties.Count > 0
            ? entity.KeyProperties
            : DirectRelationshipFacts.TryGetProperty(domain, entity, "Id", analysis, out _)
                ? ["Id"]
                : [];
        if (keyNames.Count == 0)
            return "string.Empty";
        var parts = new List<string>();
        foreach (var keyName in keyNames) {
            if (!DirectRelationshipFacts.TryGetProperty(domain, entity, keyName, analysis, out var property)) {
                parts.Add("string.Empty");
                continue;
            }
            var member = $"entity.{Escape(ContractValueShape.PropertyName(property.Name))}";
            if (property.Type.TypeName is "Text" or "String") {
                var optional = property.Constraints.Any(constraint => constraint is OptionalConstraint);
                parts.Add(optional ? $"({member} ?? string.Empty)" : member);
            }
            else {
                parts.Add(
                    $"(System.Convert.ToString((object?){member}, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty)");
            }
        }
        return string.Join(" + \",\" + ", parts);
    }

    private sealed record DomainEntry(
        Domain Domain, string Id, bool HasHandlers = false, AnalysisResult? Analysis = null,
        bool HasDbContext = false, ArtifactCatalog? Catalog = null);
}
