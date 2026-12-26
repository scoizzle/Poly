using System.Text;

using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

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
/// domain project and wires typed outbox/event handler adapters and operation adapter hooks.
/// No domain project merges another domain's entities or shares a DbContext; a consumer project
/// references only the contracts project.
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
        var surfaces = new Dictionary<string, ImportedContract>(StringComparer.Ordinal);
        var domainSurfaces = new Dictionary<string, ImportedContract>(StringComparer.Ordinal);
        foreach (var entry in domains) {
            try {
                var producer = new InternalDomainProducer();
                var surface = producer.Produce(entry.Domain);
                surfaces[surface.Name] = surface;
                domainSurfaces[entry.Domain.Name] = surface;
            }
            catch (InvalidOperationException) {
                // An unexportable domain is not used as a sibling; it still gets its own project
                // and contributes no cross-domain contract surface.
            }
        }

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
        contracts.AppendLine("public sealed record OutboxIntent(");
        contracts.AppendLine("    string EventId,");
        contracts.AppendLine("    string ProducerDomain,");
        contracts.AppendLine("    string EventName,");
        contracts.AppendLine("    string IdempotencyKey,");
        contracts.AppendLine("    string PayloadType,");
        contracts.AppendLine("    string PayloadJson);");
        contracts.AppendLine();
        contracts.AppendLine("public interface IOutbox {");
        contracts.AppendLine("    void Enqueue(OutboxIntent intent);");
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
        contracts.AppendLine("    System.Threading.Tasks.Task HandleAsync(EventEnvelope<TPayload> envelope, System.Threading.CancellationToken cancellationToken = default);");
        contracts.AppendLine("}");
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
        files.Add(new WorkspaceGeneratedFile("Host/Host.csproj", HostProject(domains)));
        files.Add(new WorkspaceGeneratedFile("Host/WorkspaceHost.cs", host.ToString()));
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
            foreach (var property in valueType.Properties)
                sb.Append("    public ").Append(MapType(property.Type.TypeName, surface.Name)).Append(' ').Append(Escape(property.Name))
                    .AppendLine(" { get; init; } = default!;");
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
                sb.Append("    System.Threading.Tasks.Task<global::Poly.Generated.Contracts.ContractCallResult> ")
                    .Append(MethodName(endpoint.Name)).Append("Async(")
                    .Append(MapType(endpoint.PayloadType.TypeName, surface.Name))
                    .Append(" request, System.Threading.CancellationToken cancellationToken = default);").AppendLine();
            }
            sb.AppendLine("}");
        }
        return sb.ToString();
    }

    private static void EmitHost(
        StringBuilder sb,
        IReadOnlyList<DomainEntry> domains,
        IReadOnlyDictionary<string, ImportedContract> surfaces) {
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Threading;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine();
        sb.AppendLine("namespace Poly.Generated.Host;");
        sb.AppendLine();
        sb.AppendLine("public sealed class WorkspaceOutbox : global::Poly.Generated.Contracts.IOutbox {");
        sb.AppendLine("    private readonly Queue<global::Poly.Generated.Contracts.OutboxIntent> _queue = new();");
        sb.AppendLine("    public int Count => _queue.Count;");
        sb.AppendLine("    public void Enqueue(global::Poly.Generated.Contracts.OutboxIntent intent) {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(intent);");
        sb.AppendLine("        _queue.Enqueue(intent);");
        sb.AppendLine("    }");
        sb.AppendLine("    public IReadOnlyList<global::Poly.Generated.Contracts.OutboxIntent> Pending => _queue.ToArray();");
        sb.AppendLine("    public async Task<int> DrainAsync(Func<global::Poly.Generated.Contracts.OutboxIntent, CancellationToken, Task> deliver, CancellationToken cancellationToken = default) {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(deliver);");
        sb.AppendLine("        var delivered = 0;");
        sb.AppendLine("        while (_queue.Count > 0) {");
        sb.AppendLine("            cancellationToken.ThrowIfCancellationRequested();");
        sb.AppendLine("            var intent = _queue.Dequeue();");
        sb.AppendLine("            await deliver(intent, cancellationToken).ConfigureAwait(false);");
        sb.AppendLine("            delivered++;");
        sb.AppendLine("        }");
        sb.AppendLine("        return delivered;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("public sealed class WorkspaceComposition {");
        sb.AppendLine("    public WorkspaceOutbox Outbox { get; } = new();");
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
                sb.Append("public sealed class ").Append(className).Append(" : ").AppendLine(interfaceName).AppendLine(" {");
                foreach (var endpoint in operations) {
                    var payload = MapType(endpoint.PayloadType.TypeName, contract.Name);
                    sb.Append("    public Func<").Append(payload)
                        .Append(", System.Threading.CancellationToken, System.Threading.Tasks.Task<global::Poly.Generated.Contracts.ContractCallResult>>? ")
                        .Append(MethodName(endpoint.Name)).Append("Handler { get; init; }").AppendLine();
                    sb.Append("    public System.Threading.Tasks.Task<global::Poly.Generated.Contracts.ContractCallResult> ")
                        .Append(MethodName(endpoint.Name)).Append("Async(").Append(payload)
                        .Append(" request, System.Threading.CancellationToken cancellationToken = default) => (")
                        .Append(MethodName(endpoint.Name)).Append("Handler ?? throw new InvalidOperationException(\"No handler registered for ")
                        .Append(contract.Name).Append('.').Append(endpoint.Name)
                        .Append("\")).Invoke(request, cancellationToken);").AppendLine();
                }
                sb.AppendLine("}");
                sb.AppendLine();
            }

        }

        // Event handler adapters are derived from bound consumer contracts where the producer
        // surface exports an event endpoint. Analysis facts are not carried on CompileResult's
        // Domain here; binding names/resolved endpoint metadata are reproduced by matching the
        // imported contract endpoint names.
        foreach (var entry in domains) {
            var domain = entry.Domain;
            foreach (var binding in domain.ContractBindings) {
                var contract = domain.ImportedContracts.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, binding.ContractName, StringComparison.Ordinal));
                if (contract is null || !surfaces.ContainsKey(contract.Name))
                    continue;
                var endpoint = contract.Endpoints.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, binding.EndpointName, StringComparison.Ordinal)
                    || string.Equals(candidate.SourceName ?? candidate.Name, binding.EndpointName, StringComparison.Ordinal));
                if (endpoint is null || endpoint.Kind != ContractEndpointKind.Event)
                    continue;
                var payload = MapType(endpoint.PayloadType.TypeName, contract.Name);
                var className = $"{Escape(domain.Name)}{Escape(binding.Name)}EventHandler";
                sb.Append("public sealed class ").Append(className)
                    .Append(" : global::Poly.Generated.Contracts.IEventContractHandler<").Append(payload).AppendLine("> {");
                sb.Append("    private readonly Func<").Append(payload).Append(", System.Threading.CancellationToken, System.Threading.Tasks.Task> _handle;").AppendLine();
                sb.Append("    public ").Append(className).Append("(Func<").Append(payload)
                    .Append(", System.Threading.CancellationToken, System.Threading.Tasks.Task> handle) {").AppendLine();
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(handle);");
                sb.AppendLine("        _handle = handle;");
                sb.AppendLine("    }");
                sb.Append("    public System.Threading.Tasks.Task HandleAsync(global::Poly.Generated.Contracts.EventEnvelope<").Append(payload)
                    .AppendLine("> envelope, System.Threading.CancellationToken cancellationToken = default) {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(envelope);");
                sb.AppendLine("        return _handle(envelope.Payload, cancellationToken);");
                sb.AppendLine("    }");
                sb.AppendLine("}");
                sb.AppendLine();
            }
        }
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
