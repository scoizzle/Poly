using System.Text;

using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Extensions.CSharp;

namespace Poly.Compilation;

/// <summary>One generated workspace file relative to the <c>poly build</c> output directory.</summary>
public sealed record WorkspaceGeneratedFile(string RelativePath, string Text);

/// <summary>The workspace-level C# files generated alongside the per-domain projects.</summary>
public sealed record WorkspaceCSharpPlan(
    IReadOnlyList<WorkspaceGeneratedFile> Files,
    IReadOnlySet<string> ConsumerDomains);

/// <summary>
/// #1518 v1.3 workspace C# projection: a generated <c>Contracts</c> project (one namespace per
/// contract owner carrying exported enums, value types, payload/event records, entity reference
/// records and operation ports), and a <c>Host</c> composition project that references every
/// domain project and wires typed synchronous in-context event/operation dispatch adapters.
/// Owned-domain event propagation dispatches synchronously in the caller's execution context
/// (default); the transactional outbox contract is an explicit storage-transaction port for
/// external/async boundaries (third-party APIs or cross-service relays) and the Host never emits
/// an in-memory outbox queue. No domain project merges another domain's entities or shares a
/// DbContext; a consumer project references only the contracts project.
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
            .Select(unit => new DomainEntry(unit.Domain!, unit.Domain!.Name.ToLowerInvariant()))
            .OrderBy(entry => entry.Domain.Name, StringComparer.Ordinal)
            .ToList();
        var surfaceIndex = BuildSurfaceIndex(domains);
        var surfaces = surfaceIndex.ByContract;
        var domainSurfaces = surfaceIndex.ByDomain;

        var files = new List<WorkspaceGeneratedFile>();
        var contracts = new StringBuilder();
        contracts.AppendLine("namespace Poly.Generated.Contracts;");
        contracts.AppendLine();
        contracts.AppendLine("public sealed record ContractCallResult(bool Succeeded, string? ErrorMessage, string? ErrorKind, string? ElementPath, string? Guard) {");
        contracts.AppendLine("    public static ContractCallResult Success() => new(true, null, null, null, null);");
        contracts.AppendLine("    public static ContractCallResult Failure(string message, string? kind = null, string? elementPath = null, string? guard = null) =>");
        contracts.AppendLine("        new(false, message ?? throw new System.ArgumentNullException(nameof(message)), kind, elementPath, guard);");
        contracts.AppendLine("}");
        contracts.AppendLine();
        contracts.AppendLine("public enum OutboxBoundaryKind {");
        contracts.AppendLine("    ThirdPartyApi = 1,");
        contracts.AppendLine("    CrossServiceRelay = 2,");
        contracts.AppendLine("}");
        contracts.AppendLine();
        contracts.AppendLine("public static class TransactionalOutboxBoundary {");
        contracts.AppendLine("    public static void RequireExternal(OutboxBoundaryKind boundary) {");
        contracts.AppendLine("        if (boundary != OutboxBoundaryKind.ThirdPartyApi && boundary != OutboxBoundaryKind.CrossServiceRelay)");
        contracts.AppendLine("            throw new System.ArgumentOutOfRangeException(nameof(boundary), \"A transactional outbox is only valid at an external/async boundary.\");");
        contracts.AppendLine("    }");
        contracts.AppendLine();
        contracts.AppendLine("    public static void RequireAppendInTransaction(IStorageUnitOfWork? unitOfWork, OutboxBoundaryKind boundary) {");
        contracts.AppendLine("        RequireExternal(boundary);");
        contracts.AppendLine("        if (unitOfWork is null)");
        contracts.AppendLine("            throw new System.ArgumentNullException(nameof(unitOfWork));");
        contracts.AppendLine("        if (!unitOfWork.IsActive)");
        contracts.AppendLine("            throw new System.InvalidOperationException(\"A transactional outbox record must be appended in the producer's active storage transaction/unit of work.\");");
        contracts.AppendLine("    }");
        contracts.AppendLine("}");
        contracts.AppendLine();
        contracts.AppendLine("public interface IStorageUnitOfWork {");
        contracts.AppendLine("    bool IsActive { get; }");
        contracts.AppendLine("}");
        contracts.AppendLine();
        contracts.AppendLine("public sealed record TransactionalOutboxRecord(");
        contracts.AppendLine("    string EventId,");
        contracts.AppendLine("    string ProducerDomain,");
        contracts.AppendLine("    string EventName,");
        contracts.AppendLine("    string IdempotencyKey,");
        contracts.AppendLine("    string PayloadType,");
        contracts.AppendLine("    string PayloadJson);");
        contracts.AppendLine();
        contracts.AppendLine("public abstract class TransactionalOutbox {");
        contracts.AppendLine("    protected TransactionalOutbox(OutboxBoundaryKind boundary) {");
        contracts.AppendLine("        TransactionalOutboxBoundary.RequireExternal(boundary);");
        contracts.AppendLine("        Boundary = boundary;");
        contracts.AppendLine("    }");
        contracts.AppendLine();
        contracts.AppendLine("    public OutboxBoundaryKind Boundary { get; }");
        contracts.AppendLine();
        contracts.AppendLine("    public void AppendInTransaction(IStorageUnitOfWork unitOfWork, TransactionalOutboxRecord record) {");
        contracts.AppendLine("        TransactionalOutboxBoundary.RequireAppendInTransaction(unitOfWork, Boundary);");
        contracts.AppendLine("        System.ArgumentNullException.ThrowIfNull(record);");
        contracts.AppendLine("        AppendCore(unitOfWork, record);");
        contracts.AppendLine("    }");
        contracts.AppendLine();
        contracts.AppendLine("    protected abstract void AppendCore(IStorageUnitOfWork unitOfWork, TransactionalOutboxRecord record);");
        contracts.AppendLine("}");
        contracts.AppendLine();
        contracts.AppendLine("public sealed record EventEnvelope<TPayload>(");
        contracts.AppendLine("    string EventId,");
        contracts.AppendLine("    string ProducerDomain,");
        contracts.AppendLine("    string EventName,");
        contracts.AppendLine("    string IdempotencyKey,");
        contracts.AppendLine("    TPayload Payload);");
        contracts.AppendLine();
        contracts.AppendLine("public interface IEventContractHandler<TPayload> {");
        contracts.AppendLine("    ContractCallResult Handle(EventEnvelope<TPayload> envelope);");
        contracts.AppendLine("}");
        contracts.AppendLine();
        contracts.AppendLine("public sealed class WorkspaceExecutionContext {");
        contracts.AppendLine("    private readonly System.Func<System.Func<ContractCallResult>, ContractCallResult> _run;");
        contracts.AppendLine("    private readonly System.Threading.AsyncLocal<int> _depth = new();");
        contracts.AppendLine();
        contracts.AppendLine("    public WorkspaceExecutionContext() : this(static action => action()) { }");
        contracts.AppendLine();
        contracts.AppendLine("    public WorkspaceExecutionContext(System.Func<System.Func<ContractCallResult>, ContractCallResult> run) {");
        contracts.AppendLine("        _run = run ?? throw new System.ArgumentNullException(nameof(run));");
        contracts.AppendLine("    }");
        contracts.AppendLine();
        contracts.AppendLine("    public static WorkspaceExecutionContext InContext { get; } = new();");
        contracts.AppendLine();
        contracts.AppendLine("    public ContractCallResult Run(System.Func<ContractCallResult> action) {");
        contracts.AppendLine("        System.ArgumentNullException.ThrowIfNull(action);");
        contracts.AppendLine("        if (_depth.Value > 0)");
        contracts.AppendLine("            return action();");
        contracts.AppendLine("        _depth.Value = 1;");
        contracts.AppendLine("        try {");
        contracts.AppendLine("            return _run(action);");
        contracts.AppendLine("        }");
        contracts.AppendLine("        finally {");
        contracts.AppendLine("            _depth.Value = 0;");
        contracts.AppendLine("        }");
        contracts.AppendLine("    }");
        contracts.AppendLine("}");
        files.Add(new WorkspaceGeneratedFile("Poly.Runtime/Poly.Runtime.cs", CSharpEmit.RuntimeSource()));
        files.Add(new WorkspaceGeneratedFile("Poly.Runtime/Poly.Runtime.csproj", RuntimeProject()));
        files.Add(new WorkspaceGeneratedFile("Contracts/Contracts.cs", contracts.ToString()));
        files.Add(new WorkspaceGeneratedFile("Contracts/Contracts.csproj", ContractsProject()));

        var consumerDomains = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in domains) {
            if (!domainSurfaces.TryGetValue(entry.Domain.Name, out var surface))
                continue;
            files.Add(new WorkspaceGeneratedFile(
                $"Contracts/{Escape(OwnerNamespace(surface.Name))}.cs", OwnerContracts(surface)));
            if (entry.Domain.ImportedContracts.Count > 0)
                consumerDomains.Add(entry.Domain.Name);
        }

        var host = new StringBuilder();
        EmitHost(host, domains, surfaces);
        var integration = new StringBuilder();
        EmitHostIntegration(integration, domains, surfaces);
        files.Add(new WorkspaceGeneratedFile("Host/Host.csproj", HostProject(domains)));
        files.Add(new WorkspaceGeneratedFile("Host/WorkspaceHost.cs", host.ToString()));
        files.Add(new WorkspaceGeneratedFile("Host/WorkspaceIntegration.cs", integration.ToString()));
        files.Add(new WorkspaceGeneratedFile("PolyWorkspace.slnx", Solution(domains)));

        return new WorkspaceCSharpPlan(files, consumerDomains);
    }

    private static string ContractsProject() =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
        + "  <PropertyGroup>\n"
        + "    <TargetFramework>net11.0</TargetFramework>\n"
        + "    <Nullable>enable</Nullable>\n"
        + "    <ImplicitUsings>disable</ImplicitUsings>\n"
        + "    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>\n"
        + "  </PropertyGroup>\n"
        + "</Project>\n";

    private static string RuntimeProject() =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
        + "  <PropertyGroup>\n"
        + "    <TargetFramework>net11.0</TargetFramework>\n"
        + "    <Nullable>enable</Nullable>\n"
        + "    <ImplicitUsings>disable</ImplicitUsings>\n"
        + "    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>\n"
        + "  </PropertyGroup>\n"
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

    private static string OwnerContracts(ImportedContract surface) {
        var ns = $"Poly.Generated.{OwnerNamespace(surface.Name)}";
        var sb = new StringBuilder();
        sb.AppendLine("// Generated contract surface for owner '" + surface.SourceIdentifier + "'. No domain implementation or state.");
        sb.AppendLine();
        sb.AppendLine($"namespace {ns};");
        sb.AppendLine();
        foreach (var enumType in surface.Enums.OrderBy(e => e.Name, StringComparer.Ordinal)) {
            sb.Append("public enum ").Append(Escape(enumType.Name)).Append(" { ");
            sb.Append(string.Join(", ", enumType.MemberNames.Select(Escape)));
            sb.AppendLine(" }");
            sb.AppendLine();
        }
        foreach (var entityKey in surface.EntityKeys.OrderBy(e => e.Entity, StringComparer.Ordinal)) {
            sb.Append("public sealed record ").Append(Escape(entityKey.ReferenceTypeName)).AppendLine(" {");
            foreach (var field in entityKey.KeyFields)
                sb.Append("    public ").Append(MapType(field.TypeName, surface.Name)).Append(' ').Append(Escape(field.Name))
                    .AppendLine(" { get; init; } = default!;");
            sb.AppendLine("}");
            sb.AppendLine();
        }
        foreach (var valueType in surface.Types.OrderBy(t => t.Name, StringComparer.Ordinal)) {
            sb.Append("public sealed record ").Append(Escape(valueType.Name)).AppendLine(" {");
            foreach (var property in valueType.Properties) {
                var mapped = MapType(property.Type.TypeName, surface.Name);
                var isEnum = surface.Enums.Any(candidate =>
                    string.Equals(candidate.Name, property.Type.TypeName, StringComparison.Ordinal));
                var isValuePrimitive = property.Type.TypeName is
                    "Number" or "Int64" or "Int" or "Int32" or "Boolean" or "Bool"
                    or "Decimal" or "Float" or "Double" or "Float32" or "Float64"
                    or "Uuid" or "Guid" or "Date" or "Time" or "DateTime" or "Timestamp"
                    or "Duration" or "TimeSpan";
                sb.Append("    public ").Append(mapped);
                if (isEnum)
                    sb.Append('?');
                sb.Append(' ').Append(Escape(property.Name)).Append(" { get; init; }");
                if (!isEnum && !isValuePrimitive)
                    sb.Append(" = default!;");
                sb.AppendLine();
            }
            sb.AppendLine("}");
            sb.AppendLine();
        }
        var operations = surface.Endpoints
            .Where(endpoint => endpoint.Kind == ContractEndpointKind.Operation)
            .OrderBy(endpoint => endpoint.Name, StringComparer.Ordinal)
            .ToList();
        if (operations.Count > 0 || surface.Endpoints.Count > 0) {
            sb.Append("public interface I").Append(Escape(OwnerNamespace(surface.Name))).AppendLine("Operations {");
            foreach (var endpoint in operations) {
                sb.Append("    global::Poly.Generated.Contracts.ContractCallResult ")
                    .Append(MethodName(endpoint.Name)).Append('(')
                    .Append(MapType(endpoint.PayloadType.TypeName, surface.Name))
                    .Append(" request);").AppendLine();
            }
            sb.AppendLine("}");
        }
        return sb.ToString();
    }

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
            }
            if (domainSurfaces.TryGetValue(entry.Domain.Name, out var own))
                AddSurface(own);
            foreach (var contract in entry.Domain.ImportedContracts.OrderBy(c => c.Name, StringComparer.Ordinal)) {
                if (surfaces.TryGetValue(contract.Name, out var owner))
                    AddSurface(owner);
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
        ContractEndpoint Endpoint,
        string PayloadType,
        string ProducerNamespace,
        string ProducerDomainId,
        IReadOnlyList<(string Name, string TypeName)> PayloadProperties);

    private static void EmitHost(
        StringBuilder sb,
        IReadOnlyList<DomainEntry> domains,
        IReadOnlyDictionary<string, ImportedContract> surfaces) {
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine();
        sb.AppendLine("namespace Poly.Generated.Host;");
        sb.AppendLine();
        sb.AppendLine("public sealed class WorkspaceComposition {");
        sb.Append("    public static IReadOnlyList<string> Domains => new[] { ");
        sb.Append(string.Join(", ", domains.Select(entry => "\"" + entry.Domain.Name + "\"")));
        sb.AppendLine(" };");
        sb.AppendLine("}");
        sb.AppendLine();

        foreach (var entry in domains) {
            var domain = entry.Domain;
            foreach (var contract in domain.ImportedContracts.OrderBy(c => c.Name, StringComparer.Ordinal)) {
                if (!surfaces.TryGetValue(contract.Name, out var ownerSurface))
                    continue;
                var operations = ownerSurface.Endpoints
                    .Where(endpoint => endpoint.Kind == ContractEndpointKind.Operation)
                    .OrderBy(endpoint => endpoint.Name, StringComparer.Ordinal)
                    .ToList();
                if (operations.Count == 0)
                    continue;
                var className = $"{Escape(domain.Name)}{Escape(OwnerNamespace(contract.Name))}OperationAdapter";
                var interfaceName = $"global::Poly.Generated.{OwnerNamespace(contract.Name)}.I{Escape(OwnerNamespace(contract.Name))}Operations";
                sb.Append("public sealed partial class ").Append(className).Append(" : ").AppendLine(interfaceName).AppendLine(" {");
                sb.AppendLine("    public global::Poly.Generated.Contracts.WorkspaceExecutionContext ExecutionContext { get; init; } = global::Poly.Generated.Contracts.WorkspaceExecutionContext.InContext;");
                foreach (var endpoint in operations) {
                    var payload = MapType(endpoint.PayloadType.TypeName, contract.Name);
                    sb.Append("    public System.Func<").Append(payload)
                        .Append(", global::Poly.Generated.Contracts.ContractCallResult>? ")
                        .Append(MethodName(endpoint.Name)).Append("Handler { get; init; }").AppendLine();
                    sb.Append("    public global::Poly.Generated.Contracts.ContractCallResult ")
                        .Append(MethodName(endpoint.Name)).Append('(').Append(payload)
                        .AppendLine(" request) {");
                    sb.Append("        return ExecutionContext.Run(() => ")
                        .Append(MethodName(endpoint.Name)).Append("Handler is { } handler").AppendLine();
                    sb.Append("            ? handler(request)").AppendLine();
                    sb.Append("            : global::Poly.Generated.Contracts.ContractCallResult.Failure(\"No handler registered for ")
                        .Append(contract.Name).Append('.').Append(endpoint.Name).AppendLine("\", \"MissingHandler\"));");
                    sb.AppendLine("    }");
                }
                sb.AppendLine("}");
                sb.AppendLine();
            }
        }

        // Event adapters and dispatchers are derived from bound consumer contracts whose producer
        // surface exports a matching event endpoint. Each dispatcher runs every bound handler
        // synchronously in the caller's execution context (or a supplied shared storage/transaction
        // boundary) in deterministic consumer/binding order and returns the first failure.
        var eventBindings = BuildEventBindings(domains, surfaces);
        foreach (var item in eventBindings) {
            var payload = item.PayloadType;
            var className = $"{Escape(item.Consumer.Domain.Name)}{Escape(item.Binding.Name)}EventHandler";
            sb.Append("public sealed partial class ").Append(className)
                .Append(" : global::Poly.Generated.Contracts.IEventContractHandler<").Append(payload)
                .AppendLine("> {");
            sb.Append("    private readonly System.Func<global::Poly.Generated.Contracts.EventEnvelope<").Append(payload)
                .Append(">, global::Poly.Generated.Contracts.ContractCallResult> _handle;").AppendLine();
            sb.Append("    public ").Append(className).Append("(System.Func<global::Poly.Generated.Contracts.EventEnvelope<").Append(payload)
                .Append(">, global::Poly.Generated.Contracts.ContractCallResult> handle) {").AppendLine();
            sb.AppendLine("        ArgumentNullException.ThrowIfNull(handle);");
            sb.AppendLine("        _handle = handle;");
            sb.AppendLine("    }");
            sb.Append("    public global::Poly.Generated.Contracts.ContractCallResult Handle(global::Poly.Generated.Contracts.EventEnvelope<")
                .Append(payload).AppendLine("> envelope) {");
            sb.AppendLine("        ArgumentNullException.ThrowIfNull(envelope);");
            sb.AppendLine("        return _handle(envelope);");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            sb.AppendLine();
        }

        foreach (var group in eventBindings
            .GroupBy(item => (item.OwnerName, item.Endpoint.Name, item.PayloadType))
            .OrderBy(group => group.Key.OwnerName, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Name, StringComparer.Ordinal)) {
            var payload = group.Key.PayloadType;
            var dispatcherName = $"{Escape(group.Key.OwnerName)}{Escape(group.Key.Name)}EventDispatcher";
            var handlers = group.ToList();
            sb.Append("public sealed partial class ").Append(dispatcherName).AppendLine(" {");
            foreach (var item in handlers) {
                var handlerProperty = $"{Escape(item.Consumer.Domain.Name)}{Escape(item.Binding.Name)}Handler";
                sb.Append("    public global::Poly.Generated.Contracts.IEventContractHandler<").Append(payload)
                    .Append(">? ").Append(handlerProperty).AppendLine(" { get; init; }");
            }
            sb.AppendLine("    public global::Poly.Generated.Contracts.WorkspaceExecutionContext ExecutionContext { get; init; } = global::Poly.Generated.Contracts.WorkspaceExecutionContext.InContext;");
            sb.AppendLine();
            sb.Append("    public global::Poly.Generated.Contracts.ContractCallResult Dispatch(global::Poly.Generated.Contracts.EventEnvelope<")
                .Append(payload).AppendLine("> envelope) {");
            sb.AppendLine("        ArgumentNullException.ThrowIfNull(envelope);");
            sb.AppendLine("        return ExecutionContext.Run(() => {");
            sb.AppendLine("            global::Poly.Generated.Contracts.ContractCallResult? firstFailure = null;");
            for (var index = 0; index < handlers.Count; index++) {
                var item = handlers[index];
                var handlerProperty = $"{Escape(item.Consumer.Domain.Name)}{Escape(item.Binding.Name)}Handler";
                sb.Append("            var handler").Append(index).Append(" = ").Append(handlerProperty).AppendLine(";");
                sb.Append("            if (handler").Append(index).AppendLine(" is null) {");
                sb.Append("                firstFailure ??= global::Poly.Generated.Contracts.ContractCallResult.Failure(\"No handler registered for ")
                    .Append(group.Key.OwnerName).Append('.').Append(group.Key.Name).Append(" -> ")
                    .Append(item.Consumer.Domain.Name).Append('.').Append(item.Binding.Name).AppendLine(".\", \"MissingHandler\");");
                sb.AppendLine("            }");
                sb.AppendLine("            else {");
                sb.Append("                var result").Append(index).Append(" = handler").Append(index).AppendLine(".Handle(envelope);");
                sb.Append("                if (!result").Append(index).AppendLine(".Succeeded)");
                sb.Append("                    firstFailure ??= result").Append(index).AppendLine(";");
                sb.AppendLine("            }");
            }
            sb.AppendLine("            return firstFailure ?? global::Poly.Generated.Contracts.ContractCallResult.Success();");
            sb.AppendLine("        });");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            sb.AppendLine();
        }
    }

    private static void EmitHostIntegration(
        StringBuilder sb,
        IReadOnlyList<DomainEntry> domains,
        IReadOnlyDictionary<string, ImportedContract> surfaces) {
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine();
        sb.AppendLine("namespace Poly.Generated.Host;");
        sb.AppendLine();
        EmitContractResultsHelper(sb);
        sb.AppendLine();

        foreach (var entry in domains) {
            var domain = entry.Domain;
            foreach (var contract in domain.ImportedContracts.OrderBy(c => c.Name, StringComparer.Ordinal)) {
                if (!surfaces.TryGetValue(contract.Name, out var ownerSurface))
                    continue;
                var operations = ownerSurface.Endpoints
                    .Where(endpoint => endpoint.Kind == ContractEndpointKind.Operation)
                    .OrderBy(endpoint => endpoint.Name, StringComparer.Ordinal)
                    .ToList();
                if (operations.Count == 0)
                    continue;
                var className = $"{Escape(domain.Name)}{Escape(OwnerNamespace(contract.Name))}OperationAdapter";
                EmitOperationAdapterTargetConstructors(sb, entry, contract, operations, className);
            }
        }

        // Provider implementations of each exported operation contract: each method invokes
        // the real provider-domain entity action through its public API. A request resolver
        // selects the target instance by key per call; Target remains the single-instance shortcut.
        foreach (var entry in domains) {
            var surface = surfaces.Values.FirstOrDefault(candidate =>
                string.Equals(candidate.SourceIdentifier, entry.Domain.Name, StringComparison.Ordinal)
                && candidate.Endpoints.Any(endpoint => endpoint.Kind == ContractEndpointKind.Operation));
            if (surface is null)
                continue;
            var operations = surface.Endpoints
                .Where(endpoint => endpoint.Kind == ContractEndpointKind.Operation)
                .OrderBy(endpoint => endpoint.Name, StringComparer.Ordinal)
                .ToList();
            var owner = OwnerNamespace(surface.Name);
            var className = $"{Escape(owner)}ContractOperations";
            sb.Append("public sealed class ").Append(className)
                .Append(" : global::Poly.Generated.").Append(owner).Append(".I").Append(Escape(owner))
                .AppendLine("Operations {");
            foreach (var endpoint in operations) {
                var payload = MapType(endpoint.PayloadType.TypeName, surface.Name);
                var methodName = MethodName(endpoint.Name);
                var targetField = $"{methodName}Target";
                var resolverField = $"{methodName}TargetResolver";
                var targetEntity = entry.Domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, endpoint.TargetEntity, StringComparison.Ordinal));
                if (targetEntity is not null) {
                    var targetType = $"global::{Escape(entry.Domain.Name)}.{Escape(targetEntity.Name)}";
                    sb.Append("    public ").Append(targetType).Append("? ").Append(targetField).AppendLine(" { get; init; }");
                    sb.Append("    public System.Func<").Append(payload).Append(", ").Append(targetType)
                        .Append("?>? ").Append(resolverField).AppendLine(" { get; init; }");
                }
                sb.Append("    public global::Poly.Generated.Contracts.ContractCallResult ")
                    .Append(methodName).Append('(').Append(payload).AppendLine(" request) {");
                if (targetEntity is null) {
                    sb.Append("        return global::Poly.Generated.Contracts.ContractCallResult.Failure(\"No target entity for ")
                        .Append(surface.Name).Append('.').Append(endpoint.Name).AppendLine("\", \"MissingTarget\");");
                }
                else {
                    var actionName = endpoint.SourceName ?? endpoint.Name;
                    sb.Append("        var target = ").Append(resolverField).Append(" is { } resolve ? resolve(request) : ")
                        .Append(targetField).AppendLine(";");
                    sb.AppendLine("        if (target is null) {");
                    sb.Append("            return global::Poly.Generated.Contracts.ContractCallResult.Failure(\"No target registered for ")
                        .Append(surface.Name).Append('.').Append(endpoint.Name).AppendLine("\", \"MissingTarget\");");
                    sb.AppendLine("        }");
                    sb.Append("        return WorkspaceContractResults.FromDomainResult(target.")
                        .Append(Escape(actionName)).AppendLine("(request));");
                }
                sb.AppendLine("    }");
            }
            sb.AppendLine("}");
            sb.AppendLine();
        }

        var eventBindings = BuildEventBindings(domains, surfaces);
        foreach (var item in eventBindings) {
            var payload = item.PayloadType;
            var className = $"{Escape(item.Consumer.Domain.Name)}{Escape(item.Binding.Name)}EventHandler";
            var domainInterface = $"global::{Escape(item.ProducerNamespace)}.I{Escape(item.Endpoint.Name)}Handler";
            sb.Append("public sealed partial class ").Append(className)
                .Append(" : ").AppendLine(domainInterface).AppendLine(" {");
            EmitEventHandlerTargetConstructor(sb, item, className);
            EmitEventHandlerDomainHandle(sb, item, payload, "Handle(envelope)");
            sb.AppendLine("}");
            sb.AppendLine();
        }

        foreach (var group in eventBindings
            .GroupBy(item => (item.OwnerName, item.Endpoint.Name, item.PayloadType))
            .OrderBy(group => group.Key.OwnerName, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Name, StringComparer.Ordinal)) {
            var payload = group.Key.PayloadType;
            var dispatcherName = $"{Escape(group.Key.OwnerName)}{Escape(group.Key.Name)}EventDispatcher";
            var first = group.First();
            var ownerInterface = $"global::{Escape(first.ProducerNamespace)}.I{Escape(first.Endpoint.Name)}Handler";
            sb.Append("public sealed partial class ").Append(dispatcherName)
                .Append(" : ").AppendLine(ownerInterface).AppendLine(" {");
            EmitEventHandlerDomainHandle(sb, first, payload, "Dispatch(envelope)");
            if (first.Endpoint.ObservableEntity is { Length: > 0 } entityName) {
                sb.Append("    public void AttachTo(global::").Append(Escape(first.ProducerNamespace)).Append('.')
                    .Append(Escape(entityName)).AppendLine(" target) {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(target);");
                sb.Append("        target.").Append(Escape(first.Endpoint.Name)).AppendLine("Handler = this;");
                sb.AppendLine("    }");
            }
            sb.AppendLine("}");
            sb.AppendLine();
        }
    }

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
                    string.Equals(candidate.Name, binding.EndpointName, StringComparison.Ordinal)
                    || string.Equals(candidate.SourceName ?? candidate.Name, binding.EndpointName, StringComparison.Ordinal));
                if (endpoint is null || endpoint.Kind != ContractEndpointKind.Event)
                    continue;
                var producer = domains.FirstOrDefault(candidate =>
                    string.Equals(candidate.Domain.Name, ownerSurface.SourceIdentifier, StringComparison.Ordinal))
                    ?? entry;
                var payload = MapType(endpoint.PayloadType.TypeName, contract.Name);
                var payloadValue = ownerSurface.Types.FirstOrDefault(type =>
                    string.Equals(type.Name, endpoint.PayloadType.TypeName, StringComparison.Ordinal));
                var payloadProperties = payloadValue is null
                    ? []
                    : payloadValue.Properties
                        .Select(property => (property.Name, property.Type.TypeName))
                        .ToList();
                eventBindings.Add(new EventBindingEntry(
                    entry, binding, OwnerNamespace(contract.Name), endpoint, payload,
                    producer.Domain.Name, producer.Id, payloadProperties));
            }
        }
        return eventBindings;
    }

    private static void EmitContractResultsHelper(StringBuilder sb) {
        sb.AppendLine("internal static class WorkspaceContractResults {");
        sb.AppendLine("    public static global::Poly.Generated.Contracts.ContractCallResult FromDomainResult(global::Poly.Runtime.IDomainResult result) {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(result);");
        sb.AppendLine("        return result.IsSuccess");
        sb.AppendLine("            ? global::Poly.Generated.Contracts.ContractCallResult.Success()");
        sb.AppendLine("            : global::Poly.Generated.Contracts.ContractCallResult.Failure(");
        sb.AppendLine("                result.ErrorMessage ?? result.Error?.Message ?? \"Domain operation failed.\",");
        sb.AppendLine("                result.Error?.Kind.ToString(), result.Error?.ElementPath, result.Error?.Guard);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static global::Poly.Runtime.DomainResult ToDomainResult(global::Poly.Generated.Contracts.ContractCallResult result) {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(result);");
        sb.AppendLine("        if (result.Succeeded)");
        sb.AppendLine("            return global::Poly.Runtime.DomainResult.Success();");
        sb.AppendLine("        // Unknown contract failure kinds (for example transport MissingHandler) fall back to Constraint.");
        sb.AppendLine("        var kind = global::System.Enum.TryParse<global::Poly.Runtime.DomainFailureKind>(result.ErrorKind, ignoreCase: false, out var parsed)");
        sb.AppendLine("            ? parsed : global::Poly.Runtime.DomainFailureKind.Constraint;");
        sb.AppendLine("        var message = result.ErrorMessage ?? \"Contract operation failed.\";");
        sb.AppendLine("        var error = kind switch {");
        foreach (var kind in Enum.GetValues<Poly.DomainModeling.Lowering.FailureKind>()) {
            var name = kind.ToString();
            sb.Append("            global::Poly.Runtime.DomainFailureKind.").Append(name)
                .Append(" => global::Poly.Runtime.DomainFailure.").Append(name)
                .AppendLine("(message, result.ElementPath, result.Guard),");
        }
        sb.AppendLine("            _ => global::Poly.Runtime.DomainFailure.Constraint(message, result.ElementPath, result.Guard),");
        sb.AppendLine("        };");
        sb.AppendLine("        return global::Poly.Runtime.DomainResult.Failure(error);");
        sb.AppendLine("    }");
        sb.AppendLine("}");
    }

    private static void EmitOperationAdapterTargetConstructors(
        StringBuilder sb,
        DomainEntry consumer,
        ImportedContract contract,
        IReadOnlyList<ContractEndpoint> operations,
        string className) {
        var bound = new List<(string Entity, string Action, string Endpoint)>();
        foreach (var binding in consumer.Domain.ContractBindings) {
            if (!string.Equals(binding.ContractName, contract.Name, StringComparison.Ordinal))
                continue;
            var endpoint = operations.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, binding.EndpointName, StringComparison.Ordinal)
                || string.Equals(candidate.SourceName ?? candidate.Name, binding.EndpointName, StringComparison.Ordinal));
            if (endpoint is null)
                continue;
            var target = FindAction(consumer.Domain, binding.ActionName);
            if (target is null || target.Value.Action.Parameters.Count != 1)
                continue;
            var parameterType = target.Value.Action.Parameters[0].Type.TypeName;
            if (!string.Equals(parameterType, endpoint.PayloadType.TypeName, StringComparison.Ordinal))
                continue;
            bound.Add((target.Value.Entity.Name, target.Value.Action.Name, endpoint.Name));
        }
        if (bound.Count == 0)
            return;
        sb.Append("public sealed partial class ").Append(className).AppendLine(" {");
        sb.Append("    public ").Append(className).AppendLine("() { }");
        foreach (var group in bound.GroupBy(item => item.Entity, StringComparer.Ordinal)) {
            var items = group.DistinctBy(item => (item.Endpoint, item.Action)).ToList();
            sb.Append("    public ").Append(className).Append("(global::").Append(Escape(consumer.Domain.Name)).Append('.')
                .Append(Escape(group.Key)).AppendLine(" target) {");
            sb.AppendLine("        ArgumentNullException.ThrowIfNull(target);");
            foreach (var item in items) {
                sb.Append("        ").Append(MethodName(item.Endpoint))
                    .Append("Handler = request => WorkspaceContractResults.FromDomainResult(target.")
                    .Append(Escape(item.Action)).AppendLine("(request));");
            }
            sb.AppendLine("    }");
        }
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static void EmitEventHandlerTargetConstructor(
        StringBuilder sb, EventBindingEntry item, string className) {
        var target = FindAction(item.Consumer.Domain, item.Binding.ActionName);
        if (target is null || target.Value.Action.Parameters.Count != 1)
            return;
        var parameterType = target.Value.Action.Parameters[0].Type.TypeName;
        if (!string.Equals(parameterType, item.Endpoint.PayloadType.TypeName, StringComparison.Ordinal))
            return;
        sb.Append("    public ").Append(className).Append("(global::").Append(Escape(item.Consumer.Domain.Name)).Append('.')
            .Append(Escape(target.Value.Entity.Name)).AppendLine(" target) {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(target);");
        sb.Append("        _handle = envelope => WorkspaceContractResults.FromDomainResult(target.")
            .Append(Escape(target.Value.Action.Name)).AppendLine("(envelope.Payload));");
        sb.AppendLine("    }");
    }

    private static void EmitEventHandlerDomainHandle(
        StringBuilder sb, EventBindingEntry item, string payload, string dispatchCall) {
        var parameters = item.PayloadProperties
            .Select(property => (property.Name, Type: MapType(property.TypeName, item.OwnerName)))
            .ToList();
        sb.Append("    public global::Poly.Runtime.DomainResult Handle(");
        sb.Append(string.Join(", ", parameters.Select(parameter =>
            parameter.Type + " " + Escape(parameter.Name))));
        sb.AppendLine(") {");
        sb.Append("        var payload = new ").Append(payload);
        if (parameters.Count == 0) {
            sb.AppendLine("();");
        }
        else {
            sb.AppendLine(" {");
            foreach (var parameter in parameters)
                sb.Append("            ").Append(Escape(parameter.Name)).Append(" = ")
                    .Append(Escape(parameter.Name)).AppendLine(",");
            sb.AppendLine("        };");
        }
        sb.Append("        var envelope = new global::Poly.Generated.Contracts.EventEnvelope<").Append(payload)
            .AppendLine(">(");
        sb.AppendLine("            global::System.Guid.NewGuid().ToString(\"N\"),");
        sb.Append("            \"").Append(item.ProducerDomainId).AppendLine("\",");
        sb.Append("            \"").Append(item.Endpoint.Name).AppendLine("\",");
        sb.AppendLine("            global::System.Guid.NewGuid().ToString(\"N\"),");
        sb.AppendLine("            payload);");
        sb.Append("        return WorkspaceContractResults.ToDomainResult(").Append(dispatchCall).AppendLine(");");
        sb.AppendLine("    }");
    }

    private static (Entity Entity, Poly.DomainModeling.Ontology.Action Action)? FindAction(Domain domain, string actionName) {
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

    private static string MapType(string typeName, string owner) => typeName switch {
        "Text" or "String" => "string",
        "Number" or "Int64" => "long",
        "Int" or "Int32" => "int",
        "Boolean" or "Bool" => "bool",
        "Decimal" => "decimal",
        "Float" or "Double" => "double",
        "Float32" => "float",
        "Uuid" or "Guid" => "global::System.Guid",
        "Date" => "global::System.DateOnly",
        "Time" => "global::System.TimeOnly",
        "DateTime" or "Timestamp" => "global::System.DateTime",
        "Duration" or "TimeSpan" => "global::System.TimeSpan",
        "Binary" => "byte[]",
        _ => $"global::Poly.Generated.{Escape(OwnerNamespace(owner))}.{Escape(typeName)}",
    };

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

    private sealed record DomainEntry(Domain Domain, string Id);
}
