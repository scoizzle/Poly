using System.Text;

using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Extensions.CSharp;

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
            .Select(unit => new DomainEntry(unit.Domain!, unit.Domain!.Name.ToLowerInvariant()))
            .OrderBy(entry => entry.Domain.Name, StringComparer.Ordinal)
            .ToList();
        var surfaceIndex = BuildSurfaceIndex(domains);
        var surfaces = surfaceIndex.ByContract;
        var domainSurfaces = surfaceIndex.ByDomain;

        var projectDomains = ProjectDomainNames(domains, workspaceUnits);
        var files = new List<WorkspaceGeneratedFile>();
        var contracts = new StringBuilder();
        EmitContractsCore(contracts);
        files.Add(new WorkspaceGeneratedFile("Poly.Runtime/Poly.Runtime.cs", CSharpEmit.RuntimeSource()));
        files.Add(new WorkspaceGeneratedFile("Poly.Runtime/Poly.Runtime.csproj", RuntimeProject()));
        files.Add(new WorkspaceGeneratedFile("Contracts/Contracts.cs", contracts.ToString()));
        files.Add(new WorkspaceGeneratedFile("Contracts/Contracts.csproj", ContractsProject()));

        var consumerDomains = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in domains) {
            if (!domainSurfaces.TryGetValue(entry.Domain.Name, out var surface))
                continue;
            if (!SurfaceHasContent(surface))
                continue;
            files.Add(new WorkspaceGeneratedFile(
                $"Contracts/{Escape(OwnerNamespace(surface.Name))}.cs", OwnerContracts(surface)));
            if (entry.Domain.ImportedContracts.Count > 0)
                consumerDomains.Add(entry.Domain.Name);
        }

        var operationBindings = BuildOperationBindings(domains, surfaces);
        var eventBindings = BuildEventBindings(domains, surfaces);
        var host = new StringBuilder();
        EmitHost(host, domains, surfaces, operationBindings, eventBindings);
        var integration = new StringBuilder();
        EmitHostIntegration(integration, domains, surfaces, operationBindings, eventBindings);
        var emittedDomains = domains
            .Where(entry => projectDomains.Contains(entry.Domain.Name))
            .ToList();
        files.Add(new WorkspaceGeneratedFile("Host/Host.csproj", HostProject(emittedDomains)));
        files.Add(new WorkspaceGeneratedFile("Host/WorkspaceHost.cs", host.ToString()));
        files.Add(new WorkspaceGeneratedFile("Host/WorkspaceIntegration.cs", integration.ToString()));
        files.Add(new WorkspaceGeneratedFile("PolyWorkspace.slnx", Solution(emittedDomains)));

        return new WorkspaceCSharpPlan(files, consumerDomains, projectDomains);
    }

    private static bool SurfaceHasContent(ImportedContract surface) =>
        surface.Enums.Count > 0
        || surface.EntityKeys.Count > 0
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

    private static void EmitContractsCore(StringBuilder sb) {
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Threading;");
        sb.AppendLine();
        sb.AppendLine("namespace Poly.Generated.Contracts;");
        sb.AppendLine();
        sb.AppendLine("public enum ContractErrorKind");
        sb.AppendLine("{");
        foreach (var kind in Enum.GetValues<Poly.DomainModeling.Lowering.FailureKind>())
            sb.AppendLine($"    {kind},");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("public sealed record ContractCallResult");
        sb.AppendLine("{");
        sb.AppendLine("    private ContractCallResult(bool succeeded, string? errorMessage, ContractErrorKind? errorKind, string? elementPath, string? guard)");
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
        sb.AppendLine("    public ContractErrorKind? ErrorKind { get; }");
        sb.AppendLine("    public string? ElementPath { get; }");
        sb.AppendLine("    public string? Guard { get; }");
        sb.AppendLine();
        sb.AppendLine("    public static ContractCallResult Success() => new(true, null, null, null, null);");
        sb.AppendLine();
        sb.AppendLine("    public static ContractCallResult Failure(");
        sb.AppendLine("        string message,");
        sb.AppendLine("        ContractErrorKind kind = ContractErrorKind.Constraint,");
        sb.AppendLine("        string? elementPath = null,");
        sb.AppendLine("        string? guard = null) =>");
        sb.AppendLine("        new(false, message ?? throw new ArgumentNullException(nameof(message)), kind, elementPath, guard);");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("public sealed record ContractCallResult<T>");
        sb.AppendLine("{");
        sb.AppendLine("    private ContractCallResult(bool succeeded, T? value, string? errorMessage, ContractErrorKind? errorKind, string? elementPath, string? guard)");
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
        sb.AppendLine("    public ContractErrorKind? ErrorKind { get; }");
        sb.AppendLine("    public string? ElementPath { get; }");
        sb.AppendLine("    public string? Guard { get; }");
        sb.AppendLine();
        sb.AppendLine("    public static ContractCallResult<T> Success(T value) => new(true, value, null, null, null, null);");
        sb.AppendLine();
        sb.AppendLine("    public static ContractCallResult<T> Failure(");
        sb.AppendLine("        string message,");
        sb.AppendLine("        ContractErrorKind kind = ContractErrorKind.Constraint,");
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
        sb.AppendLine("    string PayloadJson);");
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
        sb.AppendLine("    TPayload Payload);");
        sb.AppendLine();
        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// One execution or transaction boundary shared by a workspace composition's adapters and dispatchers.");
        sb.AppendLine("/// Nested <see cref=\"Run(Func{ContractCallResult})\"/> calls join the outer boundary.");
        sb.AppendLine("/// The supplied <c>run</c> delegate must roll back when the action throws or returns a failed result.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("public sealed class WorkspaceExecutionContext");
        sb.AppendLine("{");
        sb.AppendLine("    private readonly Func<Func<ContractCallResult>, ContractCallResult> _run;");
        sb.AppendLine("    private readonly AsyncLocal<int> _depth = new();");
        sb.AppendLine();
        sb.AppendLine("    public WorkspaceExecutionContext() : this(static action => action())");
        sb.AppendLine("    {");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public WorkspaceExecutionContext(Func<Func<ContractCallResult>, ContractCallResult> run)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(run);");
        sb.AppendLine("        _run = run;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static WorkspaceExecutionContext InContext { get; } = new();");
        sb.AppendLine();
        sb.AppendLine("    public ContractCallResult Run(Func<ContractCallResult> action)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(action);");
        sb.AppendLine("        if (_depth.Value > 0)");
        sb.AppendLine("            return action();");
        sb.AppendLine("        _depth.Value = 1;");
        sb.AppendLine("        try");
        sb.AppendLine("        {");
        sb.AppendLine("            return _run(action);");
        sb.AppendLine("        }");
        sb.AppendLine("        finally");
        sb.AppendLine("        {");
        sb.AppendLine("            _depth.Value = 0;");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public ContractCallResult<T> Run<T>(Func<ContractCallResult<T>> action)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(action);");
        sb.AppendLine("        ContractCallResult<T>? captured = null;");
        sb.AppendLine("        var boundary = Run(() =>");
        sb.AppendLine("        {");
        sb.AppendLine("            captured = action();");
        sb.AppendLine("            return captured.Succeeded");
        sb.AppendLine("                ? ContractCallResult.Success()");
        sb.AppendLine("                : ContractCallResult.Failure(");
        sb.AppendLine("                    captured.ErrorMessage ?? \"Contract operation failed.\",");
        sb.AppendLine("                    captured.ErrorKind ?? ContractErrorKind.Constraint,");
        sb.AppendLine("                    captured.ElementPath,");
        sb.AppendLine("                    captured.Guard);");
        sb.AppendLine("        });");
        sb.AppendLine("        if (captured is not null && ReferenceEquals(boundary, captured))");
        sb.AppendLine("            return captured;");
        sb.AppendLine("        if (boundary.Succeeded && captured is not null)");
        sb.AppendLine("            return captured;");
        sb.AppendLine("        return ContractCallResult<T>.Failure(");
        sb.AppendLine("            boundary.ErrorMessage ?? \"Contract operation failed.\",");
        sb.AppendLine("            boundary.ErrorKind ?? ContractErrorKind.Constraint,");
        sb.AppendLine("            boundary.ElementPath,");
        sb.AppendLine("            boundary.Guard);");
        sb.AppendLine("    }");
        sb.AppendLine("}");
    }

    private static string OwnerContracts(ImportedContract surface) {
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
                sb.AppendLine($"    {Escape(members[i])}{(i < members.Count - 1 ? "," : "")}");
            sb.AppendLine("}");
            sb.AppendLine();
        }
        foreach (var entityKey in surface.EntityKeys.OrderBy(e => e.Entity, StringComparer.Ordinal)) {
            sb.AppendLine($"public sealed record {Escape(entityKey.ReferenceTypeName)}");
            sb.AppendLine("{");
            foreach (var field in entityKey.KeyFields)
                sb.AppendLine($"    public required {MapType(field.TypeName, surface.Name)} {Escape(PropertyName(field.Name))} {{ get; init; }}");
            sb.AppendLine("}");
            sb.AppendLine();
        }
        foreach (var valueType in surface.Types.OrderBy(t => t.Name, StringComparer.Ordinal)) {
            sb.AppendLine($"public sealed record {Escape(valueType.Name)}");
            sb.AppendLine("{");
            foreach (var property in valueType.Properties) {
                var mapped = MapType(property.Type.TypeName, surface.Name);
                var isEnum = surface.Enums.Any(candidate =>
                    string.Equals(candidate.Name, property.Type.TypeName, StringComparison.Ordinal));
                if (isEnum)
                    mapped += "?";
                sb.AppendLine($"    public required {mapped} {Escape(PropertyName(property.Name))} {{ get; init; }}");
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
                sb.AppendLine("            ContractErrorKind.MissingHandler);");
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
        if (UsesSystemContractType(bodyText) || operations.Count > 0)
            output.AppendLine();
        output.Append(bodyText);
        return output.ToString();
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
                if (contract.Endpoints.Any(endpoint => endpoint.Kind == ContractEndpointKind.Operation)) {
                    var ownerName = Escape(OwnerNamespace(contract.Name));
                    aliases.TryAdd($"I{ownerName}Operations",
                        $"global::Poly.Generated.{ownerName}.I{ownerName}Operations");
                }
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
        var scaffolding = session.PrintScaffoldingWithout(domain, analysis, catalog, contractOwned);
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
        IReadOnlyList<(string Name, string TypeName)> PayloadProperties,
        Entity? TargetEntity,
        Action? TargetAction);

    private sealed record OperationBindingEntry(
        DomainEntry Consumer,
        ContractBinding Binding,
        string OwnerName,
        ImportedContract OwnerSurface,
        ContractEndpoint Endpoint,
        Entity? TargetEntity,
        Action? TargetAction);

    private static List<OperationBindingEntry> BuildOperationBindings(
        IReadOnlyList<DomainEntry> domains,
        IReadOnlyDictionary<string, ImportedContract> surfaces) {
        var result = new List<OperationBindingEntry>();
        foreach (var entry in domains) {
            foreach (var binding in entry.Domain.ContractBindings) {
                var contract = entry.Domain.ImportedContracts.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, binding.ContractName, StringComparison.Ordinal));
                if (contract is null || !surfaces.TryGetValue(contract.Name, out var ownerSurface))
                    continue;
                var endpoint = ownerSurface.Endpoints.FirstOrDefault(candidate =>
                    candidate.Kind == ContractEndpointKind.Operation
                    && (string.Equals(candidate.Name, binding.EndpointName, StringComparison.Ordinal)
                        || string.Equals(candidate.SourceName ?? candidate.Name, binding.EndpointName, StringComparison.Ordinal)));
                if (endpoint is null)
                    continue;
                var target = FindAction(entry.Domain, binding.ActionName);
                result.Add(new OperationBindingEntry(
                    entry, binding, OwnerNamespace(contract.Name), ownerSurface, endpoint,
                    target?.Entity, target?.Action));
            }
        }
        return result;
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
                    : payloadValue.Properties
                        .Select(property => (property.Name, property.Type.TypeName))
                        .ToList();
                var target = FindAction(entry.Domain, binding.ActionName);
                eventBindings.Add(new EventBindingEntry(
                    entry, binding, OwnerNamespace(contract.Name), ownerSurface, endpoint, payload,
                    producer.Domain.Name, producer.Id, payloadProperties, target?.Entity, target?.Action));
            }
        }
        return eventBindings;
    }

    private static void EmitHost(
        StringBuilder sb,
        IReadOnlyList<DomainEntry> domains,
        IReadOnlyDictionary<string, ImportedContract> surfaces,
        IReadOnlyList<OperationBindingEntry> operationBindings,
        IReadOnlyList<EventBindingEntry> eventBindings) {
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using Poly.Generated.Contracts;");
        foreach (var owner in BindingOwnerUsings(operationBindings, eventBindings))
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

        foreach (var group in operationBindings
            .GroupBy(item => item.OwnerName, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)) {
            EmitOperationAdapter(sb, group.Key, group.ToList());
        }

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
        IReadOnlyList<OperationBindingEntry> operationBindings,
        IReadOnlyList<EventBindingEntry> eventBindings) =>
        operationBindings.Select(binding => binding.OwnerName)
            .Concat(eventBindings.Select(binding => binding.OwnerName))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal);

    private static IEnumerable<string> IntegrationOwnerUsings(
        IReadOnlyList<OperationBindingEntry> operationBindings,
        IReadOnlyList<EventBindingEntry> eventBindings) =>
        operationBindings
            .Where(binding => PayloadNeedsOwnerUsing(binding.OwnerSurface, binding.Endpoint.PayloadType.TypeName))
            .Select(binding => binding.OwnerName)
            .Concat(eventBindings.Select(binding => binding.OwnerName))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal);

    private static bool PayloadNeedsOwnerUsing(ImportedContract surface, string typeName) =>
        surface.Types.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || surface.Enums.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || surface.EntityKeys.Any(key => string.Equals(key.ReferenceTypeName, typeName, StringComparison.Ordinal));

    private static void EmitOperationAdapter(
        StringBuilder sb, string owner, IReadOnlyList<OperationBindingEntry> bindings) {
        var endpoints = bindings
            .Select(binding => binding.Endpoint)
            .DistinctBy(endpoint => endpoint.Name, StringComparer.Ordinal)
            .OrderBy(endpoint => endpoint.Name, StringComparer.Ordinal)
            .ToList();
        var surface = bindings[0].OwnerSurface;
        var adapterName = $"{owner}OperationsAdapter";
        var interfaceName = $"I{owner}Operations";
        sb.AppendLine($"public sealed partial class {adapterName} : {interfaceName}");
        sb.AppendLine("{");
        sb.AppendLine("    private readonly WorkspaceExecutionContext _executionContext;");
        foreach (var endpoint in endpoints)
            sb.AppendLine($"    private readonly Func<{OperationHandlerSignature(endpoint, surface.Name)}> {HandlerFieldName(endpoint)};");
        sb.AppendLine();
        sb.Append($"    public {adapterName}(");
        sb.AppendLine();
        sb.AppendLine("        WorkspaceExecutionContext executionContext,");
        foreach (var endpoint in endpoints) {
            var parameterType = MapType(endpoint.PayloadType.TypeName, surface.Name);
            sb.AppendLine($"        Func<{parameterType}, {OperationResultType(endpoint, surface.Name)}> {HandlerParameterName(endpoint)}{(endpoint == endpoints[^1] ? ")" : ",")}");
        }
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(executionContext);");
        foreach (var endpoint in endpoints)
            sb.AppendLine($"        ArgumentNullException.ThrowIfNull({HandlerParameterName(endpoint)});");
        sb.AppendLine("        _executionContext = executionContext;");
        foreach (var endpoint in endpoints)
            sb.AppendLine($"        {HandlerFieldName(endpoint)} = {HandlerParameterName(endpoint)};");
        sb.AppendLine("    }");
        foreach (var endpoint in endpoints) {
            var parameterType = MapType(endpoint.PayloadType.TypeName, surface.Name);
            var parameter = OperationParameterName(endpoint);
            sb.AppendLine();
            sb.AppendLine($"    public {OperationResultType(endpoint, surface.Name)} {MethodName(endpoint.Name)}({parameterType} {parameter}) =>");
            sb.AppendLine($"        _executionContext.Run(() => {HandlerFieldName(endpoint)}({parameter}));");
        }
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static string OperationHandlerSignature(ContractEndpoint endpoint, string owner) =>
        $"{MapType(endpoint.PayloadType.TypeName, owner)}, {OperationResultType(endpoint, owner)}";

    private static string HandlerFieldName(ContractEndpoint endpoint) =>
        $"_{Escape(DomainTypeMapping.ToCamelCase(MethodName(endpoint.Name)))}Handler";

    private static string HandlerParameterName(ContractEndpoint endpoint) =>
        Escape(DomainTypeMapping.ToCamelCase(MethodName(endpoint.Name)) + "Handler");

    private static void EmitEventDispatcher(
        StringBuilder sb, string dispatcherName, string owner, string endpointName, string payloadType,
        IReadOnlyList<EventBindingEntry> handlers) {
        sb.AppendLine($"public sealed partial class {dispatcherName}");
        sb.AppendLine("{");
        sb.AppendLine("    private readonly WorkspaceExecutionContext _executionContext;");
        sb.AppendLine();
        sb.AppendLine($"    public {dispatcherName}(WorkspaceExecutionContext executionContext)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(executionContext);");
        sb.AppendLine("        _executionContext = executionContext;");
        sb.AppendLine("    }");
        sb.AppendLine();
        for (var index = 0; index < handlers.Count; index++) {
            var item = handlers[index];
            var handlerProperty = HandlerPropertyName(item);
            sb.AppendLine($"    public required Func<EventEnvelope<{payloadType}>, ContractCallResult> {handlerProperty} {{ get; init; }}");
        }
        sb.AppendLine();
        sb.AppendLine($"    public ContractCallResult Dispatch(EventEnvelope<{payloadType}> envelope)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(envelope);");
        sb.AppendLine("        return _executionContext.Run(() =>");
        sb.AppendLine("        {");
        for (var index = 0; index < handlers.Count; index++)
            sb.AppendLine($"            var handler{index} = {HandlerPropertyName(handlers[index])};");
        for (var index = 0; index < handlers.Count; index++) {
            var item = handlers[index];
            sb.AppendLine($"            if (handler{index} is null)");
            sb.AppendLine($"                return ContractCallResult.Failure(\"No handler registered for {owner}.{endpointName} -> {item.Consumer.Domain.Name}.{item.Binding.Name}.\", ContractErrorKind.MissingHandler);");
        }
        for (var index = 0; index < handlers.Count; index++) {
            sb.AppendLine($"            var result{index} = handler{index}(envelope);");
            sb.AppendLine($"            if (!result{index}.Succeeded)");
            sb.AppendLine($"                return result{index};");
        }
        sb.AppendLine("            return ContractCallResult.Success();");
        sb.AppendLine("        });");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static string HandlerPropertyName(EventBindingEntry item) =>
        $"{Escape(item.Consumer.Domain.Name)}{Escape(item.Binding.Name)}Handler";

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
        IReadOnlyList<OperationBindingEntry> operationBindings,
        IReadOnlyList<EventBindingEntry> eventBindings) {
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using Poly.Runtime;");
        sb.AppendLine("using Poly.Generated.Contracts;");
        foreach (var owner in IntegrationOwnerUsings(operationBindings, eventBindings))
            sb.AppendLine($"using Poly.Generated.{Escape(owner)};");
        sb.AppendLine();
        sb.AppendLine("namespace Poly.Generated.Host;");
        sb.AppendLine();
        EmitContractResultsHelper(sb);
        sb.AppendLine();

        // The provider adapter is the single public implementation of each operation interface.
        // Its convenience constructor targets the provider entity's real action, never a consumer stub.
        foreach (var entry in domains) {
            var surface = surfaces.Values.FirstOrDefault(candidate =>
                string.Equals(candidate.SourceIdentifier, entry.Domain.Name, StringComparison.Ordinal)
                && candidate.Endpoints.Any(endpoint => endpoint.Kind == ContractEndpointKind.Operation));
            if (surface is null)
                continue;
            var boundNames = operationBindings
                .Where(binding => string.Equals(binding.OwnerName, OwnerNamespace(surface.Name), StringComparison.Ordinal))
                .Select(binding => binding.Endpoint.Name)
                .ToHashSet(StringComparer.Ordinal);
            var operations = surface.Endpoints
                .Where(endpoint => endpoint.Kind == ContractEndpointKind.Operation
                    && boundNames.Contains(endpoint.Name))
                .OrderBy(endpoint => endpoint.Name, StringComparer.Ordinal)
                .ToList();
            if (operations.Count == 0)
                continue;
            var targetEntityNames = operations
                .Select(endpoint => endpoint.TargetEntity)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (targetEntityNames.Count != 1 || targetEntityNames[0] is not { } targetEntityName)
                continue;
            var targetEntity = entry.Domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
                string.Equals(candidate.Name, targetEntityName, StringComparison.Ordinal));
            if (targetEntity is null)
                continue;
            var owner = OwnerNamespace(surface.Name);
            var adapterName = $"{Escape(owner)}OperationsAdapter";
            var targetType = $"global::{Escape(entry.Domain.Name)}.{Escape(targetEntity.Name)}";
            sb.AppendLine($"public sealed partial class {adapterName}");
            sb.AppendLine("{");
            sb.AppendLine($"    public {adapterName}(");
            sb.AppendLine("        WorkspaceExecutionContext executionContext,");
            sb.AppendLine($"        {targetType} target)");
            sb.AppendLine("        : this(");
            sb.AppendLine("            executionContext,");
            for (var i = 0; i < operations.Count; i++) {
                var endpoint = operations[i];
                var parameter = OperationParameterName(endpoint);
                var actionName = endpoint.SourceName ?? endpoint.Name;
                sb.AppendLine($"            {parameter} => WorkspaceContractResults.FromDomainResult(target.{Escape(actionName)}({parameter})){(i < operations.Count - 1 ? "," : ")")}");
            }
            sb.AppendLine("    {");
            sb.AppendLine("        ArgumentNullException.ThrowIfNull(target);");
            sb.AppendLine("    }");
            if (operations.Count == 1) {
                var endpoint = operations[0];
                var parameter = OperationParameterName(endpoint);
                var payload = MapType(endpoint.PayloadType.TypeName, surface.Name);
                var actionName = endpoint.SourceName ?? endpoint.Name;
                sb.AppendLine();
                sb.AppendLine($"    public {adapterName}(");
                sb.AppendLine("        WorkspaceExecutionContext executionContext,");
                sb.AppendLine($"        Func<{payload}, {targetType}?> targetResolver)");
                sb.AppendLine("        : this(");
                sb.AppendLine("            executionContext,");
                sb.AppendLine($"            {parameter} =>");
                sb.AppendLine("            {");
                sb.AppendLine($"                var target = targetResolver({parameter});");
                sb.AppendLine("                return target is null");
                sb.AppendLine($"                    ? ContractCallResult.Failure(\"No target registered for {surface.Name}.{endpoint.Name}\", ContractErrorKind.MissingTarget)");
                sb.AppendLine($"                    : WorkspaceContractResults.FromDomainResult(target.{Escape(actionName)}({parameter}));");
                sb.AppendLine("            })");
                sb.AppendLine("    {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(targetResolver);");
                sb.AppendLine("    }");
            }
            sb.AppendLine("}");
            sb.AppendLine();
        }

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

    private static bool ActionMatchesEndpoint(Action? action, ContractEndpoint endpoint) {
        if (action is null)
            return false;
        if (endpoint.ResultType is null)
            return action.Result.Members.Count == 0;
        return action.Result.Members.Count > 0
            && string.Equals(action.Result.Members[0].Type.TypeName, endpoint.ResultType.TypeName, StringComparison.Ordinal);
    }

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
        sb.AppendLine("            ToContractErrorKind(result.Error?.Kind),");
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
        sb.AppendLine("            ToContractErrorKind(result.Error?.Kind),");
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
        sb.AppendLine("        string? message, ContractErrorKind? kind, string? elementPath, string? guard)");
        sb.AppendLine("    {");
        sb.AppendLine("        var text = message ?? \"Contract operation failed.\";");
        sb.AppendLine("        return ToDomainFailureKind(kind) switch");
        sb.AppendLine("        {");
        foreach (var kind in Enum.GetValues<Poly.DomainModeling.Lowering.FailureKind>()) {
            var name = kind.ToString();
            sb.AppendLine($"            DomainFailureKind.{name} => DomainFailure.{name}(text, elementPath, guard),");
        }
        sb.AppendLine("            _ => DomainFailure.Constraint(text, elementPath, guard),");
        sb.AppendLine("        };");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    private static ContractErrorKind ToContractErrorKind(DomainFailureKind? kind) =>");
        sb.AppendLine("        kind switch");
        sb.AppendLine("        {");
        foreach (var kind in Enum.GetValues<Poly.DomainModeling.Lowering.FailureKind>()) {
            var name = kind.ToString();
            sb.AppendLine($"            DomainFailureKind.{name} => ContractErrorKind.{name},");
        }
        sb.AppendLine("            _ => ContractErrorKind.Constraint,");
        sb.AppendLine("        };");
        sb.AppendLine();
        sb.AppendLine("    private static DomainFailureKind ToDomainFailureKind(ContractErrorKind? kind) =>");
        sb.AppendLine("        kind switch");
        sb.AppendLine("        {");
        foreach (var kind in Enum.GetValues<Poly.DomainModeling.Lowering.FailureKind>()) {
            var name = kind.ToString();
            sb.AppendLine($"            ContractErrorKind.{name} => DomainFailureKind.{name},");
        }
        sb.AppendLine("            _ => DomainFailureKind.Constraint,");
        sb.AppendLine("        };");
        sb.AppendLine("}");
    }

    private static void EmitEventHandlerTargetClass(StringBuilder sb, EventBindingEntry item) {
        var payload = item.PayloadType;
        var className = $"{Escape(item.Consumer.Domain.Name)}{Escape(item.Binding.Name)}EventHandler";
        var domainInterface = $"global::{Escape(item.ProducerNamespace)}.I{Escape(item.Endpoint.Name)}Handler";
        sb.AppendLine($"public sealed class {className} : {domainInterface}");
        sb.AppendLine("{");
        if (item.TargetEntity is not null && item.TargetAction is not null
            && item.TargetAction.Parameters.Count == 1
            && string.Equals(item.TargetAction.Parameters[0].Type.TypeName, item.Endpoint.PayloadType.TypeName, StringComparison.Ordinal)) {
            var targetType = $"global::{Escape(item.Consumer.Domain.Name)}.{Escape(item.TargetEntity.Name)}";
            sb.AppendLine($"    private readonly {targetType} _target;");
            sb.AppendLine();
            sb.AppendLine($"    public {className}({targetType} target)");
            sb.AppendLine("    {");
            sb.AppendLine("        ArgumentNullException.ThrowIfNull(target);");
            sb.AppendLine("        _target = target;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.Append($"    public DomainResult Handle(");
            sb.Append(string.Join(", ", item.PayloadProperties.Select(property =>
                $"{MapType(property.TypeName, item.OwnerName)} {Escape(DomainTypeMapping.ToCamelCase(property.Name))}")));
            sb.AppendLine(")");
            sb.AppendLine("    {");
            sb.AppendLine($"        var payload = new {payload}");
            sb.AppendLine("        {");
            foreach (var property in item.PayloadProperties)
                sb.AppendLine($"            {Escape(PropertyName(property.Name))} = {Escape(DomainTypeMapping.ToCamelCase(property.Name))},");
            sb.AppendLine("        };");
            var entityName = item.Endpoint.ObservableEntity ?? item.Endpoint.TargetEntity ?? "";
            var keyParts = string.Join(", ", new[] {
                $"\"{item.ProducerDomainId}\"",
                $"\"{item.Endpoint.Name}\"",
                $"\"{entityName}\"",
            }.Concat(item.PayloadProperties.Select(property =>
                $"payload.{Escape(PropertyName(property.Name))}")));
            sb.AppendLine($"        var __idempotencyKey = KeyCodec.Canonical({keyParts});");
            sb.AppendLine($"        var envelope = new EventEnvelope<{payload}>(");
            sb.AppendLine("            __idempotencyKey,");
            sb.AppendLine($"            \"{item.ProducerDomainId}\",");
            sb.AppendLine($"            \"{item.Endpoint.Name}\",");
            sb.AppendLine("            __idempotencyKey,");
            sb.AppendLine("            payload);");
            sb.AppendLine("        return WorkspaceContractResults.ToDomainResult(Handle(envelope));");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine($"    public ContractCallResult Handle(EventEnvelope<{payload}> envelope)");
            sb.AppendLine("    {");
            sb.AppendLine("        ArgumentNullException.ThrowIfNull(envelope);");
            sb.AppendLine($"        return WorkspaceContractResults.FromDomainResult(_target.{Escape(item.Binding.ActionName)}(envelope.Payload));");
            sb.AppendLine("    }");
        }
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static void EmitEventDispatcherDomainBridge(
        StringBuilder sb, string dispatcherName, string owner, string endpointName, string payloadType,
        IReadOnlyList<EventBindingEntry> handlers) {
        var first = handlers[0];
        var domainInterface = $"global::{Escape(first.ProducerNamespace)}.I{Escape(first.Endpoint.Name)}Handler";
        sb.AppendLine($"public sealed partial class {dispatcherName} : {domainInterface}");
        sb.AppendLine("{");
        sb.Append($"    public DomainResult Handle(");
        sb.Append(string.Join(", ", first.PayloadProperties.Select(property =>
            $"{MapType(property.TypeName, first.OwnerName)} {Escape(DomainTypeMapping.ToCamelCase(property.Name))}")));
        sb.AppendLine(")");
        sb.AppendLine("    {");
        sb.AppendLine($"        var payload = new {payloadType}");
        sb.AppendLine("        {");
        foreach (var property in first.PayloadProperties)
            sb.AppendLine($"            {Escape(PropertyName(property.Name))} = {Escape(DomainTypeMapping.ToCamelCase(property.Name))},");
        sb.AppendLine("        };");
        var entityName = first.Endpoint.ObservableEntity ?? first.Endpoint.TargetEntity ?? "";
        var keyParts = string.Join(", ", new[] {
            $"\"{first.ProducerDomainId}\"",
            $"\"{first.Endpoint.Name}\"",
            $"\"{entityName}\"",
        }.Concat(first.PayloadProperties.Select(property =>
            $"payload.{Escape(PropertyName(property.Name))}")));
        sb.AppendLine($"        var __idempotencyKey = KeyCodec.Canonical({keyParts});");
        sb.AppendLine($"        var envelope = new EventEnvelope<{payloadType}>(");
        sb.AppendLine("            __idempotencyKey,");
        sb.AppendLine($"            \"{first.ProducerDomainId}\",");
        sb.AppendLine($"            \"{first.Endpoint.Name}\",");
        sb.AppendLine("            __idempotencyKey,");
        sb.AppendLine("            payload);");
        sb.AppendLine("        return WorkspaceContractResults.ToDomainResult(Dispatch(envelope));");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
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

    private static string MapType(string typeName, string owner) => typeName switch {
        "Text" or "String" => "string",
        "Number" or "Int64" => "long",
        "Int" or "Int32" => "int",
        "Boolean" or "Bool" => "bool",
        "Decimal" => "decimal",
        "Float" or "Double" => "double",
        "Float32" => "float",
        "Uuid" or "Guid" => "Guid",
        "Date" => "DateOnly",
        "Time" => "TimeOnly",
        "DateTime" or "Timestamp" => "DateTime",
        "Duration" or "TimeSpan" => "TimeSpan",
        "Binary" => "byte[]",
        _ => Escape(typeName),
    };

    private static string PropertyName(string name) => DomainTypeMapping.ToPascalCase(name);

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

    private sealed record DomainEntry(Domain Domain, string Id);
}
