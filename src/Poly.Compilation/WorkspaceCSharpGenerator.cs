using System.Text;

using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Diagnostics;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Extensions.CSharp;
using Poly.Extensions.Http;
using Poly.Extensions.Product;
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
/// records and direct-call access interfaces), and a <c>Host</c> composition project that references
/// every domain project and wires typed synchronous in-context event dispatch and access adapters.
/// Outbound operation endpoints stay surface metadata (no generated operation port or client).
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
        using var span = PolyTracing.Start("compile.generate");
        span?.SetTag("workspace.units", workspaceUnits.Count);
        try {
            var plan = PlanCore(workspaceUnits);
            span?.SetTag("workspace.files", plan.Files.Count);
            return plan;
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    private static WorkspaceCSharpPlan PlanCore(IReadOnlyList<CompileResult> workspaceUnits) {
        var domains = workspaceUnits
            .Where(unit => unit.Domain is not null)
            .Select(unit => new DomainEntry(
                unit.Domain!,
                HasGeneratedHandlers(unit),
                unit.Analysis,
                HasGeneratedDbContext(unit),
                unit.Catalog,
                unit.SubscriptionHooks))
            .OrderBy(entry => entry.Domain.Name, StringComparer.Ordinal)
            .ToList();
        var hasCompositionViews = false;
        var surfaceIndex = BuildSurfaceIndex(domains);
        var surfaces = surfaceIndex.ByContract;
        var domainSurfaces = surfaceIndex.ByDomain;
        var referencedAccess = ReferencedAccessMembers(workspaceUnits);
        var hostTypeNames = new HashSet<string>(StringComparer.Ordinal) {
            "WorkspaceComposition", "WorkspaceContractResults", "CompositionHost", "ProblemDetailsTransport",
            "CompositionSeeding", "CompositionSeedingService", "CompositionSchemaService",
        };
        foreach (var port in domains.SelectMany(entry => entry.Domain.Ports)) {
            hostTypeNames.Add(PortInterfaceName(port.Name));
            hostTypeNames.Add(PortFallbackName(port.Name));
            hostTypeNames.Add(PortValidationName(port.Name));
        }
        if (domains.Any(entry => (entry.SubscriptionHooks ?? []).Any(hook => hook.IsBoundary))) {
            hostTypeNames.Add("SubscriptionOutboxDelivery");
            hostTypeNames.Add("ISubscriptionOutboxChannel");
            hostTypeNames.Add("WorkspaceSubscriptionOutbox");
        }
        var accessAdapters = BuildAccessAdapters(domains, surfaces, referencedAccess, hostTypeNames);
        var subscriptionAdapters = BuildSubscriptionAdapters(domains, surfaces, hostTypeNames);
        var includeCrossDomainReadCache = accessAdapters.Any(AdapterReadsCache);

        var projectDomains = ProjectDomainNames(domains, workspaceUnits);
        var files = new List<WorkspaceGeneratedFile>();
        var contracts = new StringBuilder();
        EmitContractsCore(contracts);
        files.Add(new WorkspaceGeneratedFile("Poly.Runtime/Poly.Runtime.cs", CSharpEmit.RuntimeSource(includeCrossDomainReadCache)));
        files.Add(new WorkspaceGeneratedFile("Poly.Runtime/Poly.Runtime.Http.cs", DomainFailureStatusSupport.StatusSource()));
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
                $"Contracts/{Escape(OwnerNamespace(surface.Name))}.cs", OwnerContracts(surface, referencedAccess)));
            if (entry.Domain.ImportedContracts.Count > 0)
                consumerDomains.Add(entry.Domain.Name);
        }

        var host = new StringBuilder();
        EmitHost(host, domains);
        var integration = new StringBuilder();
        EmitHostIntegration(
            integration, domains, surfaces, accessAdapters, subscriptionAdapters, includeCrossDomainReadCache);
        var compositionResult = EmitWorkspaceComposition(domains, surfaceIndex, accessAdapters, hostTypeNames);
        var composition = compositionResult?.Source;
        var compositionPlans = compositionResult?.Plans ?? [];
        var emittedDomains = domains
            .Where(entry => projectDomains.Contains(entry.Domain.Name))
            .ToList();
        var compositionHttpDomains = domains
            .Where(entry => !entry.HasDbContext
                && (entry.Domain.Views.Count > 0 || RoutedActions(entry.Domain).Count > 0 || entry.Domain.Hubs.Count > 0
                    || entry.Domain.Ports.Count > 0))
            .Where(HasViewHttpContract)
            .OrderBy(entry => entry.Domain.Name, StringComparer.Ordinal)
            .ToList();
        if (compositionHttpDomains.Count > 0)
            hasCompositionViews = true;
        var seedDomains = domains
            .Where(entry => entry.Domain.Seeds.Count > 0)
            .OrderBy(entry => entry.Domain.Name, StringComparer.Ordinal)
            .ToList();
        foreach (var seedDomain in seedDomains) {
            if (!seedDomain.HasDbContext)
                throw new InvalidOperationException(
                    $"Seed domain '{seedDomain.Domain.Name}' has no generated DbContext; seeds require a persistent owning domain.");
        }
        var hostProducers = CollectCompositionHostProducers(domains, compositionHttpDomains, compositionPlans);
        foreach (var seedDomain in seedDomains)
            hostProducers.TryAdd(seedDomain.Domain.Name, ProducerFromEntry(seedDomain));
        foreach (var subscriptionAdapter in subscriptionAdapters) {
            if (subscriptionAdapter.Producer.HasDbContext)
                hostProducers.TryAdd(subscriptionAdapter.Producer.Domain.Name, ProducerFromEntry(subscriptionAdapter.Producer));
            if (subscriptionAdapter.Consumer.HasDbContext)
                hostProducers.TryAdd(subscriptionAdapter.Consumer.Domain.Name, ProducerFromEntry(subscriptionAdapter.Consumer));
        }
        var compositionViewsNeedInMemory = hostProducers.Values.Any(ProducerNeedsInMemory);
        var hubTypeNames = new Dictionary<(string Domain, string Hub), string>();
        var usedHubNames = new HashSet<string>(hostTypeNames, StringComparer.Ordinal);
        foreach (var domain in compositionHttpDomains) {
            foreach (var hub in domain.Domain.Hubs) {
                var preferred = Escape(hub.Name);
                var hubClassName = preferred;
                for (var suffix = 2; !AllFree(hubClassName); suffix++)
                    hubClassName = preferred + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                usedHubNames.Add(hubClassName);
                usedHubNames.Add(hubClassName + "Groups");
                usedHubNames.Add(hubClassName + "PresenceState");
                hubTypeNames[(domain.Domain.Name, hub.Name)] = hubClassName;
                bool AllFree(string candidate) =>
                    !usedHubNames.Contains(candidate)
                    && !usedHubNames.Contains(candidate + "Groups")
                    && !usedHubNames.Contains(candidate + "PresenceState");
            }
        }
        var hasActorDomains = domains.Any(entry => entry.Domain.Types.OfType<Entity>().Any(e => e.Actor is not null));
        var hostNeedsAuth = compositionHttpDomains.Count > 0 && hasActorDomains;
        files.Add(new WorkspaceGeneratedFile("Host/Host.csproj", HostProject(emittedDomains, hasCompositionViews, compositionViewsNeedInMemory, hostNeedsAuth)));
        files.Add(new WorkspaceGeneratedFile("Host/WorkspaceHost.cs", host.ToString()));
        files.Add(new WorkspaceGeneratedFile("Host/WorkspaceIntegration.cs", integration.ToString()));
        if (composition is not null)
            files.Add(new WorkspaceGeneratedFile("Host/WorkspaceComposition.cs", composition));
        foreach (var domain in compositionHttpDomains) {
            foreach (var hub in domain.Domain.Hubs) {
                var hubClassName = hubTypeNames[(domain.Domain.Name, hub.Name)];
                files.Add(new WorkspaceGeneratedFile($"Host/{hubClassName}.cs", EmitHub(domain, hub, hubClassName, surfaceIndex)));
            }
        }
        foreach (var seedDomain in seedDomains) {
            files.Add(new WorkspaceGeneratedFile(
                $"{Escape(seedDomain.Domain.Name)}/{Escape(seedDomain.Domain.Name)}Seeding.cs",
                EmitDomainSeeding(seedDomain)));
        }
        if (compositionHttpDomains.Any(entry => entry.Domain.Ports.Count > 0)) {
            files.Add(new WorkspaceGeneratedFile("Host/CompositionPorts.cs", EmitCompositionPorts(compositionHttpDomains)));
        }
        if (compositionHttpDomains.Count > 0) {
            if (seedDomains.Count > 0)
                files.Add(new WorkspaceGeneratedFile("Host/CompositionSeeding.cs", EmitCompositionSeeding(seedDomains)));
            if (hostProducers.Count > 0) {
                var schemaProducers = hostProducers.Values
                    .OrderBy(producer => producer.Entry.Domain.Name, StringComparer.Ordinal)
                    .ToList();
                files.Add(new WorkspaceGeneratedFile("Host/CompositionSchema.cs",
                    EmitCompositionSchema(schemaProducers, seedDomains.Select(seed => seed.Domain.Name).ToHashSet(StringComparer.Ordinal))));
            }
            files.Add(new WorkspaceGeneratedFile("Host/Program.cs", EmitCompositionProgram()));
            files.Add(new WorkspaceGeneratedFile($"Host/{HostAppSettings.FileName}", HostAppSettings.For(hostNeedsAuth)));
            if (hostNeedsAuth)
                files.Add(new WorkspaceGeneratedFile("Host/HostAuthorization.cs", EmitHostAuthorization()));
            files.Add(new WorkspaceGeneratedFile("Host/CompositionHost.cs", EmitCompositionViewHost(
                domains, compositionHttpDomains, compositionPlans, hostProducers, accessAdapters, subscriptionAdapters, surfaceIndex, hubTypeNames)));
            foreach (var viewDomain in compositionHttpDomains) {
                if (!viewDomain.Domain.Views.Any(view => view.Sources.Count > 0))
                    continue;
                files.Add(new WorkspaceGeneratedFile(
                    $"Host/{Escape(viewDomain.Domain.Name)}Projections.cs",
                    EmitCompositionProjections(viewDomain, domains)));
            }
            files.Add(new WorkspaceGeneratedFile("Host/ProblemDetailsTransport.cs", EmitProblemDetailsTransport()));
            files.Add(new WorkspaceGeneratedFile("Host/FailureProblem.cs", DomainFailureStatusSupport.ProblemSource("Poly.Generated.Host")));
        }
        var contractModels = workspaceUnits
            .Where(unit => unit.Domain is not null && unit.Catalog is not null)
            .Select(unit => (unit.Domain!.Name, Model: HttpContractModel.FromCatalog(unit.Catalog!, unit.Domain!.Name)))
            .Where(item => item.Model is not null)
            .GroupBy(item => item.Name, StringComparer.Ordinal)
            .Select(group => group.First().Model!)
            .OrderBy(model => model.Domain, StringComparer.Ordinal)
            .ToList();
        var contractFiles = HttpContractEmitter.Plan(contractModels);
        foreach (var file in contractFiles)
            files.Add(new WorkspaceGeneratedFile(file.RelativePath, file.Text));
        files.Add(new WorkspaceGeneratedFile("PolyWorkspace.slnx", Solution(emittedDomains, contractFiles.Count > 0)));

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
        || surface.NamedTypes.Count > 0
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

    private static string HostProject(
        IReadOnlyList<DomainEntry> domains,
        bool compositionViewHost,
        bool needsInMemoryProducer,
        bool needsAuth = false) {
        var sb = new StringBuilder();
        sb.AppendLine(compositionViewHost
            ? "<Project Sdk=\"Microsoft.NET.Sdk.Web\">"
            : "<Project Sdk=\"Microsoft.NET.Sdk\">");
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
        if (needsInMemoryProducer)
            sb.AppendLine($"    <PackageReference Include=\"Microsoft.EntityFrameworkCore.InMemory\" Version=\"{PersistenceEmitLibrary.EntityFrameworkCoreVersion}\" />");
        if (needsAuth) {
            sb.AppendLine($"    <PackageReference Include=\"Microsoft.AspNetCore.Authentication.JwtBearer\" Version=\"{CSharpHostDependencies.JwtBearerVersion}\" />");
            sb.AppendLine("    <!-- NU1903 GHSA-jhxf-6qff-p2jg: transitive 10.0.2 is vulnerable; pin past audit. -->");
            sb.AppendLine($"    <PackageReference Include=\"Microsoft.Bcl.Cryptography\" Version=\"{CSharpHostDependencies.BclCryptographyVersion}\" />");
        }
        sb.AppendLine("  </ItemGroup>");
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    private static bool HasViewHttpContract(DomainEntry entry) =>
        (entry.Catalog is not null
            && HttpContractModel.FromCatalog(entry.Catalog, entry.Domain.Name) is not null)
        || entry.Domain.Extensions.Contains("http", StringComparer.Ordinal);

    private sealed record CompositionProducer(DomainEntry Entry, string Namespace, string DbContextType);

    private sealed record CompositionViewSource(
        ViewSource Source,
        CompositionProducer Producer,
        string ParameterName,
        string EntityType,
        string KeyProperty);

    private sealed class NameAllocator {
        private readonly HashSet<string> _used;

        public NameAllocator(IEnumerable<string> reserved) {
            _used = new HashSet<string>(reserved, StringComparer.Ordinal);
        }

        public string Unique(string preferred) {
            if (_used.Add(preferred))
                return preferred;
            for (var suffix = 2; ; suffix++) {
                var candidate = preferred + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (_used.Add(candidate))
                    return candidate;
            }
        }
    }

    private static readonly HashSet<string> SystemScalarClrTypes = new(StringComparer.Ordinal) {
        "Guid", "DateTime", "DateOnly", "TimeOnly", "TimeSpan",
    };

    private static bool RouteScalarUsesSystem(string domainTypeName) =>
        ContractValueShape.IsBuiltInClrType(domainTypeName)
        && SystemScalarClrTypes.Contains(ContractValueShape.ClrTypeName(domainTypeName));

    private sealed record RoutedActionInfo(Entity Entity, Action Action, ActionRoute Route);

    private static IReadOnlyList<RoutedActionInfo> RoutedActions(Domain domain) {
        var result = new List<RoutedActionInfo>();
        foreach (var entity in domain.Types.OfType<Entity>()) {
            var actions = entity.InitialStage is { } initial
                ? entity.Actions.Concat(initial.Actions)
                : entity.Actions;
            foreach (var action in actions) {
                if (action.Route is { } route)
                    result.Add(new RoutedActionInfo(entity, action, route));
            }
        }
        return result;
    }

    private static CompositionProducer ProducerFromEntry(DomainEntry producer) => new(
        producer,
        CSharpEmit.CSharpNamespace(producer.Domain),
        $"global::{CSharpEmit.CSharpNamespace(producer.Domain)}.{Escape(producer.Domain.Name + "DbContext")}");

    private static Dictionary<string, CompositionProducer> CollectCompositionHostProducers(
        IReadOnlyList<DomainEntry> domains,
        IReadOnlyList<DomainEntry> hostDomains,
        IReadOnlyList<CompositionPlan> plans) {
        var producersByName = new Dictionary<string, CompositionProducer>(StringComparer.Ordinal);
        void Add(CompositionProducer producer) =>
            producersByName.TryAdd(producer.Entry.Domain.Name, producer);
        foreach (var domain in hostDomains) {
            foreach (var view in domain.Domain.Views) {
                foreach (var source in view.Sources)
                    Add(ResolveViewProducer(domain, source, domains));
            }
            foreach (var routed in RoutedActions(domain.Domain)) {
                var plan = plans.FirstOrDefault(candidate =>
                    string.Equals(candidate.Entry.Domain.Name, domain.Domain.Name, StringComparison.Ordinal));
                var actionPlan = plan?.Actions.FirstOrDefault(candidate =>
                    string.Equals(candidate.Entity.Name, routed.Entity.Name, StringComparison.Ordinal)
                    && string.Equals(candidate.Action.Name, routed.Action.Name, StringComparison.Ordinal));
                if (actionPlan is null)
                    continue;
                foreach (var adapter in actionPlan.Adapters)
                    Add(ProducerFromEntry(adapter.Producer));
            }
        }
        return producersByName;
    }

    private static bool ProducerNeedsInMemory(CompositionProducer producer) {
        var ids = producer.Entry.Domain.Extensions;
        return !ids.Contains("sqlite", StringComparer.Ordinal)
            && !ids.Contains("sqlserver", StringComparer.Ordinal)
            && !ids.Contains("mysql", StringComparer.Ordinal);
    }

    private static bool ProducerNeedsConfiguration(CompositionProducer producer) {
        var ids = producer.Entry.Domain.Extensions;
        return ids.Contains("sqlite", StringComparer.Ordinal)
            || ids.Contains("sqlserver", StringComparer.Ordinal);
    }

    private static bool AnyViewUsesImportedEnum(IReadOnlyList<DomainEntry> viewDomains) {
        foreach (var domain in viewDomains) {
            foreach (var view in domain.Domain.Views) {
                foreach (var field in view.Fields) {
                    var source = view.Sources.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, field.SourceName, StringComparison.Ordinal));
                    if (source is null)
                        continue;
                    foreach (var contract in domain.Domain.ImportedContracts) {
                        var surface = contract.EntitySurfaces.FirstOrDefault(candidate =>
                            string.Equals(candidate.Entity, source.Entity, StringComparison.Ordinal));
                        var exportedField = surface?.Fields.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, field.FieldName, StringComparison.Ordinal));
                        var typeName = exportedField?.TypeName;
                        if (typeName is null) {
                            var key = contract.EntityKeys.FirstOrDefault(candidate =>
                                string.Equals(candidate.Entity, source.Entity, StringComparison.Ordinal));
                            var keyField = key?.KeyFields.FirstOrDefault(candidate =>
                                string.Equals(candidate.Name, field.FieldName, StringComparison.Ordinal));
                            typeName = keyField?.TypeName;
                        }
                        if (typeName is not null && contract.Enums.Any(candidate =>
                                string.Equals(candidate.Name, typeName, StringComparison.Ordinal)))
                            return true;
                    }
                }
            }
        }
        return false;
    }

    private static string CompositionTypeText(
        Domain domain, string typeName, SurfaceIndex surfaceIndex) {
        var resolved = ResolveCompositionType(domain, typeName, surfaceIndex);
        if (resolved.Namespace is null)
            return resolved.Name;
        return $"global::{resolved.Namespace}.{resolved.Name}";
    }

    private static string MapMethodCall(string method) => method.ToUpperInvariant() switch {
        "GET" => "MapGet",
        "POST" => "MapPost",
        "PUT" => "MapPut",
        "PATCH" => "MapPatch",
        "DELETE" => "MapDelete",
        _ => throw new InvalidOperationException($"Unsupported composition action route method '{method}'."),
    };

    private static string PortInterfaceName(string portName) => $"I{Escape(portName)}Port";
    private static string PortFallbackName(string portName) => $"Unavailable{Escape(portName)}Port";
    private static string PortValidationName(string portName) => $"{Escape(portName)}PortValidation";

    private static string EmitCompositionViewHost(
        IReadOnlyList<DomainEntry> domains,
        IReadOnlyList<DomainEntry> viewDomains,
        IReadOnlyList<CompositionPlan> compositionPlans,
        IReadOnlyDictionary<string, CompositionProducer> producersByName,
        IReadOnlyList<AccessAdapterEntry> accessAdapters,
        IReadOnlyList<SubscriptionAdapterEntry> subscriptionAdapters,
        SurfaceIndex surfaceIndex,
        IReadOnlyDictionary<(string Domain, string Hub), string> hubTypeNames) {
        var views = new List<(DomainEntry Domain, DomainView View, List<CompositionViewSource> Sources)>();
        foreach (var domain in viewDomains) {
            foreach (var view in domain.Domain.Views) {
                var sources = new List<CompositionViewSource>();
                foreach (var source in view.Sources) {
                    var producer = ResolveViewProducer(domain, source, domains);
                    sources.Add(new CompositionViewSource(
                        source,
                        producer,
                        source.ParameterName,
                        $"global::{producer.Namespace}.{Escape(source.Entity)}",
                        Escape(DomainTypeMapping.ToPascalCase(source.KeyField))));
                }
                views.Add((domain, view, sources));
            }
        }

        var routedActions = new List<(DomainEntry Domain, RoutedActionInfo Routed, CompositionActionPlan PlanAction, CompositionPlan Plan)>();
        foreach (var domain in viewDomains) {
            foreach (var routed in RoutedActions(domain.Domain)) {
                var plan = compositionPlans.FirstOrDefault(candidate =>
                    string.Equals(candidate.Entry.Domain.Name, domain.Domain.Name, StringComparison.Ordinal));
                var actionPlan = plan?.Actions.FirstOrDefault(candidate =>
                    string.Equals(candidate.Entity.Name, routed.Entity.Name, StringComparison.Ordinal)
                    && string.Equals(candidate.Action.Name, routed.Action.Name, StringComparison.Ordinal));
                if (plan is null || actionPlan is null)
                    throw new InvalidOperationException(
                        $"Cannot generate composition HTTP route '{routed.Entity.Name}.{routed.Action.Name}': no composition entry was planned.");
                routedActions.Add((domain, routed, actionPlan, plan));
            }
        }
        routedActions.Sort((left, right) => {
            var byDomain = string.CompareOrdinal(left.Domain.Domain.Name, right.Domain.Domain.Name);
            if (byDomain != 0)
                return byDomain;
            var byEntity = string.CompareOrdinal(left.Routed.Entity.Name, right.Routed.Entity.Name);
            return byEntity != 0 ? byEntity : string.CompareOrdinal(left.Routed.Action.Name, right.Routed.Action.Name);
        });

        var hubs = new List<(DomainEntry Domain, DomainHub Hub, string ClassName)>();
        foreach (var domain in viewDomains) {
            foreach (var hub in domain.Domain.Hubs)
                hubs.Add((domain, hub, hubTypeNames[(domain.Domain.Name, hub.Name)]));
        }
        var ports = new List<(DomainEntry Domain, DomainPort Port)>();
        foreach (var domain in viewDomains)
            foreach (var port in domain.Domain.Ports)
                ports.Add((domain, port));

        var projectionNames = viewDomains.ToDictionary(
            domain => domain.Domain.Name,
            domain => BuildViewProjectionNames(domain),
            StringComparer.Ordinal);
        var noticesByAction = new Dictionary<(string Domain, string Entity, string Action), List<(DomainEntry Domain, DomainHub Hub, string HubClass, HubNotice Notice)>>();
        foreach (var (domain, hub, hubClass) in hubs) {
            foreach (var notice in hub.Notices) {
                var key = (domain.Domain.Name, notice.AfterEntity, notice.AfterAction);
                if (!noticesByAction.TryGetValue(key, out var list))
                    noticesByAction[key] = list = [];
                list.Add((domain, hub, hubClass, notice));
            }
        }

        var routeParameterNames = views
            .SelectMany(item => item.View.Parameters)
            .Select(parameter => parameter.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var (_, hub, _) in hubs) {
            foreach (var subscription in hub.Subscriptions)
                foreach (var parameter in subscription.Parameters)
                    routeParameterNames.Add(parameter.Name);
            if (hub.Presence is { } presence)
                foreach (var field in presence.Fields)
                    routeParameterNames.Add(field.Name);
        }
        foreach (var (_, port) in ports)
            foreach (var operation in port.Operations)
                foreach (var parameter in operation.Parameters)
                    routeParameterNames.Add(parameter.Name);
        routeParameterNames.Add("args");
        var topLevelNames = new NameAllocator(routeParameterNames);
        var builderName = topLevelNames.Unique("builder");
        var appName = topLevelNames.Unique("app");
        var publishName = topLevelNames.Unique("PublishHubNotice");
        var configureServicesName = topLevelNames.Unique("configureServices");

        var authDomains = domains
            .Where(entry => entry.Domain.Types.OfType<Entity>().Any(entity => entity.Actor is not null))
            .OrderBy(entry => entry.Domain.Name, StringComparer.Ordinal)
            .ToList();
        var hasAuth = authDomains.Count > 0;
        var authHubPaths = hubs
            .Where(item => HubAuthorizationFacts.UsesActor(item.Hub))
            .Select(item => item.Hub.Path)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();
        var hasActionRoutes = routedActions.Count > 0;
        var hasHostTransaction = routedActions.Any(item =>
            item.PlanAction.MayMutate
            && item.PlanAction.MutatingAdapters.Count > 0
            && item.Routed.Action.Result.Members.Count > 0
            && item.Domain.Domain.Views.FirstOrDefault(view => string.Equals(
                    view.Name, item.Routed.Action.Result.Members[0].Type.TypeName, StringComparison.Ordinal))
                is { Sources.Count: > 0 });
        var hasViewSources = views.Any(item => item.Sources.Count > 0);
        var hasActionResponseViews = routedActions.Any(item => item.Routed.Action.Result.Members.Count > 0);
        var hasDatabase = producersByName.Count > 0;
        var hasSources = hasViewSources || hasActionResponseViews || hasDatabase;
        var usesSystem = views
            .SelectMany(item => item.View.Parameters)
            .Any(parameter => RouteScalarUsesSystem(parameter.Type.TypeName))
            || routedActions.Any(item =>
                item.Routed.Action.Parameters.Any(parameter => RouteScalarUsesSystem(parameter.Type.TypeName)));
        var hasConfiguration = producersByName.Values.Any(ProducerNeedsConfiguration);
        var hasHubs = hubs.Count > 0;
        var hasPorts = ports.Count > 0;
        var hasSeeding = producersByName.Values.Any(item => item.Entry.Domain.Seeds.Count > 0);
        var hasHubNotices = noticesByAction.Count > 0;
        var usesImportedEnum = AnyViewUsesImportedEnum(viewDomains) || hasActionRoutes || hasHubs || hasPorts;

        var header = new StringBuilder();
        header.AppendLine("// <auto-generated/>");
        header.AppendLine();
        header.AppendLine("#nullable enable");
        header.AppendLine();
        if (usesSystem || hasHubNotices)
            header.AppendLine("using System;");
        if (hasSources)
            header.AppendLine("using System.Linq;");
        if (hasSources || hasActionRoutes || hasHubNotices || hasPorts)
            header.AppendLine("using System.Threading;");
        if (hasHubNotices)
            header.AppendLine("using System.Threading.Tasks;");
        header.AppendLine("using Microsoft.AspNetCore.Builder;");
        header.AppendLine("using Microsoft.AspNetCore.Http;");
        if (hasAuth)
            header.AppendLine("using Microsoft.AspNetCore.Authentication.JwtBearer;");
        if (hasHubNotices)
            header.AppendLine("using Microsoft.AspNetCore.SignalR;");
        if (hasSources)
            header.AppendLine("using Microsoft.EntityFrameworkCore;");
        if (hasHostTransaction)
            header.AppendLine("using Microsoft.EntityFrameworkCore.Storage;");
        if (hasConfiguration)
            header.AppendLine("using Microsoft.Extensions.Configuration;");
        if (hasSources || usesImportedEnum || hasActionRoutes || hasHubs || hasPorts || hasSeeding)
            header.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        header.AppendLine();

        var sb = new StringBuilder();
        sb.AppendLine($"var {Escape(builderName)} = WebApplication.CreateBuilder(args);");
        sb.AppendLine();
        if (hasHubs) {
            sb.AppendLine($"{Escape(builderName)}.Services.AddSignalR().AddJsonProtocol(options => options.PayloadSerializerOptions.Converters.Add(new global::System.Text.Json.Serialization.JsonStringEnumConverter()));");
            foreach (var (_, hub, hubClass) in hubs) {
                if (hub.Presence is not null)
                    sb.AppendLine($"{Escape(builderName)}.Services.AddSingleton<global::Poly.Generated.Host.{hubClass}PresenceState>();");
            }
            sb.AppendLine();
        }
        if (hasPorts) {
            foreach (var (_, port) in ports) {
                sb.AppendLine(
                    $"{Escape(builderName)}.Services.AddSingleton<global::Poly.Generated.Host.{PortInterfaceName(port.Name)}, global::Poly.Generated.Host.{PortFallbackName(port.Name)}>();");
            }
        }
        if (hasDatabase)
            sb.AppendLine($"{Escape(builderName)}.Services.AddHostedService<global::Poly.Generated.Host.CompositionSchemaService>();");
        if (hasSeeding)
            sb.AppendLine($"{Escape(builderName)}.Services.AddHostedService<global::Poly.Generated.Host.CompositionSeedingService>();");
        if (usesImportedEnum) {
            sb.AppendLine(
                $"{Escape(builderName)}.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new global::System.Text.Json.Serialization.JsonStringEnumConverter()));");
        }
        foreach (var producer in producersByName.Values.OrderBy(item => item.Entry.Domain.Name, StringComparer.Ordinal)) {
            var provider = ViewProviderUse(producer, "options", Escape(builderName));
            sb.AppendLine($"{Escape(builderName)}.Services.AddDbContextFactory<{producer.DbContextType}>(options =>");
            sb.AppendLine($"    {provider});");
        }
        {
            var usedAdapterNames = new HashSet<string>(StringComparer.Ordinal);
            var usedAdapters = new List<AccessAdapterEntry>();
            string AccessInterfaceType(AccessAdapterEntry adapter) =>
                $"global::Poly.Generated.{Escape(OwnerNamespace(adapter.OwnerName))}.{Escape(adapter.InterfaceName)}";
            void UseAdapter(AccessAdapterEntry adapter) {
                if (!usedAdapterNames.Add(adapter.InterfaceName))
                    return;
                usedAdapters.Add(adapter);
                foreach (var dependency in RequiredAdapterDependencies(adapter)) {
                    var dependencyAdapter = accessAdapters.FirstOrDefault(candidate =>
                        string.Equals(
                            AccessInterfaceType(candidate),
                            dependency.CSharpType.TrimEnd('?'),
                            StringComparison.Ordinal));
                    if (dependencyAdapter is not null)
                        UseAdapter(dependencyAdapter);
                }
            }
            if (hasActionRoutes) {
                foreach (var plan in compositionPlans.Where(plan =>
                    viewDomains.Any(domain => string.Equals(domain.Domain.Name, plan.Entry.Domain.Name, StringComparison.Ordinal)))) {
                    foreach (var actionPlan in plan.Actions.Where(action => action.Action.Route is not null)) {
                        foreach (var adapter in actionPlan.Adapters)
                            UseAdapter(adapter);
                    }
                }
            }
            foreach (var subscriptionAdapter in subscriptionAdapters) {
                var selfType = $"global::{Escape(CSharpEmit.CSharpNamespace(subscriptionAdapter.Producer.Domain))}.{Escape(subscriptionAdapter.InterfaceName)}";
                foreach (var dependency in subscriptionAdapter.Dependencies) {
                    if (string.Equals(dependency.CSharpType, selfType, StringComparison.Ordinal))
                        continue;
                    var dependencyAdapter = accessAdapters.FirstOrDefault(candidate =>
                        string.Equals(AccessInterfaceType(candidate), dependency.CSharpType.TrimEnd('?'), StringComparison.Ordinal));
                    if (dependencyAdapter is not null)
                        UseAdapter(dependencyAdapter);
                }
            }
            foreach (var adapter in usedAdapters.OrderBy(item => item.ClassName, StringComparer.Ordinal)) {
                var interfaceType = AccessInterfaceType(adapter);
                var producer = adapter.Producer;
                var dbContextType = $"global::{CSharpEmit.CSharpNamespace(producer.Domain)}.{Escape(producer.Domain.Name)}DbContext";
                var dependencies = RequiredAdapterDependencies(adapter);
                var args = new List<string> {
                    $"() => sp.GetRequiredService<IDbContextFactory<{dbContextType}>>().CreateDbContext()",
                };
                foreach (var dependency in dependencies) {
                    var depType = dependency.IsOptional
                        ? dependency.CSharpType.TrimEnd('?')
                        : dependency.CSharpType;
                    var service = dependency.IsOptional
                        ? $"sp.GetService<{depType}>()"
                        : $"sp.GetRequiredService<{depType}>()";
                    args.Add($"{Escape(dependency.ParameterName)}: {service}");
                }
                sb.AppendLine($"{Escape(builderName)}.Services.AddTransient<{interfaceType}>(sp => new global::Poly.Generated.Host.{adapter.ClassName}({string.Join(", ", args)}));");
            }
            foreach (var adapter in subscriptionAdapters.OrderBy(item => item.ClassName, StringComparer.Ordinal)) {
                var interfaceType = $"global::{Escape(CSharpEmit.CSharpNamespace(adapter.Producer.Domain))}.{Escape(adapter.InterfaceName)}";
                var selfType = interfaceType;
                var producerDbType = $"global::{Escape(CSharpEmit.CSharpNamespace(adapter.Producer.Domain))}.{Escape(adapter.Producer.Domain.Name)}DbContext";
                var consumerDbType = $"global::{Escape(CSharpEmit.CSharpNamespace(adapter.Consumer.Domain))}.{Escape(adapter.Consumer.Domain.Name)}DbContext";
                var args = new List<string>();
                if (adapter.Hook.IsBoundary)
                    args.Add($"() => sp.GetRequiredService<IDbContextFactory<{producerDbType}>>().CreateDbContext()");
                args.Add($"() => sp.GetRequiredService<IDbContextFactory<{consumerDbType}>>().CreateDbContext()");
                foreach (var dependency in adapter.Dependencies) {
                    if (string.Equals(dependency.CSharpType, selfType, StringComparison.Ordinal))
                        continue;
                    var depType = dependency.IsOptional
                        ? dependency.CSharpType.TrimEnd('?')
                        : dependency.CSharpType;
                    var service = dependency.IsOptional
                        ? $"sp.GetService<{depType}>()"
                        : $"sp.GetRequiredService<{depType}>()";
                    args.Add($"{Escape(dependency.ParameterName)}: {service}");
                }
                sb.AppendLine($"{Escape(builderName)}.Services.AddTransient<{interfaceType}>(sp => new global::Poly.Generated.Host.{adapter.ClassName}({string.Join(", ", args)}));");
            }
            if (hasActionRoutes) {
                foreach (var plan in compositionPlans
                    .Where(plan => viewDomains.Any(domain => string.Equals(domain.Domain.Name, plan.Entry.Domain.Name, StringComparison.Ordinal)))
                    .Where(plan => plan.Actions.Any(action => action.Action.Route is not null))
                    .OrderBy(plan => plan.ClassName, StringComparer.Ordinal)) {
                    var args = new List<string>();
                    foreach (var parameter in plan.CtorParameters) {
                        if (parameter.DbContextType is { } dbContextType) {
                            args.Add($"() => sp.GetRequiredService<IDbContextFactory<{dbContextType}>>().CreateDbContext()");
                        }
                        else {
                            var type = parameter.CSharpType.TrimEnd('?');
                            var service = parameter.IsRequired
                                ? $"sp.GetRequiredService<{type}>()"
                                : $"sp.GetService<{type}>()";
                            args.Add($"{Escape(parameter.Name)}: {service}");
                        }
                    }
                    sb.AppendLine($"{Escape(builderName)}.Services.AddTransient<global::Poly.Generated.Host.{plan.ClassName}>(sp => new global::Poly.Generated.Host.{plan.ClassName}({string.Join(", ", args)}));");
                }
            }
        }
        if (hasAuth) {
            foreach (var domain in authDomains) {
                var ns = $"global::{Escape(CSharpEmit.CSharpNamespace(domain.Domain))}";
                sb.AppendLine($"{ns}.ActorAuthorization.AddActorAuthorization({Escape(builderName)}.Services);");
            }
            sb.AppendLine($"{Escape(builderName)}.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)");
            sb.AppendLine("    .AddJwtBearer(options =>");
            sb.AppendLine("    {");
            sb.AppendLine($"        options.Authority = {Escape(builderName)}.Configuration[\"Authentication:JwtBearer:Authority\"];");
            sb.AppendLine($"        options.Audience = {Escape(builderName)}.Configuration[\"Authentication:JwtBearer:Audience\"];");
            sb.AppendLine($"        options.TokenValidationParameters.ValidIssuer = {Escape(builderName)}.Configuration[\"Authentication:JwtBearer:Issuer\"];");
            sb.AppendLine($"        options.RequireHttpsMetadata = !global::System.String.Equals({Escape(builderName)}.Configuration[\"Authentication:JwtBearer:RequireHttpsMetadata\"], \"false\", global::System.StringComparison.OrdinalIgnoreCase);");
            if (authHubPaths.Count > 0) {
                var hubPathCondition = string.Join(" || ",
                    authHubPaths.Select(path => $"path.StartsWithSegments(\"{EscapeViewString(path)}\")"));
                sb.AppendLine("        options.Events = new JwtBearerEvents");
                sb.AppendLine("        {");
                sb.AppendLine("            OnMessageReceived = context =>");
                sb.AppendLine("            {");
                sb.AppendLine("                var path = context.HttpContext.Request.Path;");
                sb.AppendLine($"                if ({hubPathCondition})");
                sb.AppendLine("                {");
                sb.AppendLine("                    var accessToken = context.Request.Query[\"access_token\"].ToString();");
                sb.AppendLine("                    if (!global::System.String.IsNullOrEmpty(accessToken))");
                sb.AppendLine("                        context.Token = accessToken;");
                sb.AppendLine("                }");
                sb.AppendLine("                return global::System.Threading.Tasks.Task.CompletedTask;");
                sb.AppendLine("            },");
                sb.AppendLine("        };");
            }
            sb.AppendLine("    });");
            sb.AppendLine($"{Escape(builderName)}.Services.AddSingleton<global::Poly.Generated.Host.IPrincipalMapper, global::Poly.Generated.Host.DefaultPrincipalMapper>();");
            sb.AppendLine($"{Escape(builderName)}.Services.AddSingleton<global::Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, global::Poly.Generated.Host.HostAuthorizationMiddlewareResultHandler>();");
        }
        if (hasDatabase || usesImportedEnum || hasAuth)
            sb.AppendLine();
        sb.AppendLine($"{Escape(configureServicesName)}?.Invoke({Escape(builderName)}.Services);");
        sb.AppendLine($"var {Escape(appName)} = {Escape(builderName)}.Build();");
        AppendFailureLocalizers(sb, Escape(appName), producersByName.Values.Select(producer => producer.Entry.Domain)
            .Concat(routedActions.Select(routed => routed.Domain.Domain)));
        sb.AppendLine($"{Escape(appName)}.Use(async (context, next) =>");
        sb.AppendLine("{");
        sb.AppendLine("    try");
        sb.AppendLine("    {");
        sb.AppendLine("        await next(context).ConfigureAwait(false);");
        sb.AppendLine("    }");
        sb.AppendLine("    catch (global::System.Exception exception) when (!context.Response.HasStarted && exception is not global::Microsoft.AspNetCore.Http.BadHttpRequestException && !(exception is global::System.OperationCanceledException && context.RequestAborted.IsCancellationRequested))");
        sb.AppendLine("    {");
        sb.AppendLine("        var logger = context.RequestServices.GetService(typeof(global::Microsoft.Extensions.Logging.ILoggerFactory)) as global::Microsoft.Extensions.Logging.ILoggerFactory;");
        sb.AppendLine("        if (logger is not null)");
        sb.AppendLine("            global::Microsoft.Extensions.Logging.LoggerExtensions.LogError(logger.CreateLogger(\"Poly.Generated.Host\"), exception, \"Unhandled error while handling a composition route.\");");
        sb.AppendLine("        await global::Poly.Generated.Host.ProblemDetailsTransport.Status(500, \"Internal Server Error\").ExecuteAsync(context).ConfigureAwait(false);");
        sb.AppendLine("    }");
        sb.AppendLine("});");
        if (hasAuth) {
            sb.AppendLine($"{Escape(appName)}.UseAuthentication();");
            sb.AppendLine($"{Escape(appName)}.UseAuthorization();");
        }
        sb.AppendLine();
        if (hasHubNotices) {
            var hubType = "global::Microsoft.AspNetCore.SignalR.Hub";
            sb.AppendLine($"static void {publishName}<THub>(global::Microsoft.AspNetCore.SignalR.IHubContext<THub> hub, string group, string message, params object?[] args) where THub : {hubType}");
            sb.AppendLine("{");
            sb.AppendLine("    try");
            sb.AppendLine("    {");
            sb.AppendLine("        _ = hub.Clients.Group(group).SendCoreAsync(message, args)");
            sb.AppendLine("            .ContinueWith(static task => _ = task.Exception, CancellationToken.None,");
            sb.AppendLine("                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,");
            sb.AppendLine("                TaskScheduler.Default);");
            sb.AppendLine("    }");
            sb.AppendLine("    catch (Exception exception)");
            sb.AppendLine("    {");
            sb.AppendLine("        // A broken realtime transport must never fail or roll back the committed write.");
            sb.AppendLine("        global::System.Diagnostics.Debug.WriteLine(\"Realtime push failed: {0}\", exception);");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            sb.AppendLine();
        }
        var failureHelpers = new Dictionary<(string Domain, string Entity, string Action), string>();
        if (hasActionRoutes) {
            var helperNames = new NameAllocator([.. routeParameterNames, builderName, appName]);
            foreach (var (domain, routed, _, _) in routedActions) {
                if (routed.Route.Failures is not { Count: > 0 } failures)
                    continue;
                var helperName = helperNames.Unique("FailureProblem" + DomainTypeMapping.ToPascalCase(routed.Entity.Name) + DomainTypeMapping.ToPascalCase(routed.Action.Name));
                failureHelpers[(domain.Domain.Name, routed.Entity.Name, routed.Action.Name)] = helperName;
                var codeMappings = failures
                    .Where(failure => !Enum.TryParse<Poly.DomainModeling.Lowering.FailureKind>(failure.Code, ignoreCase: false, out var kind)
                        || !Enum.IsDefined(kind)
                        || !string.Equals(kind.ToString(), failure.Code, StringComparison.Ordinal))
                    .ToList();
                var kindMappings = failures
                    .Where(failure => Enum.TryParse<Poly.DomainModeling.Lowering.FailureKind>(failure.Code, ignoreCase: false, out var kind)
                        && Enum.IsDefined(kind)
                        && string.Equals(kind.ToString(), failure.Code, StringComparison.Ordinal))
                    .ToList();
                string Arguments(FailureContractEntry failure) =>
                    $"{failure.Status?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"}, "
                    + (failure.Alias is null ? "null" : $"\"{EscapeViewString(failure.Alias)}\"")
                    + (failure.Message is null ? "" : $", \"{EscapeViewString(failure.Message.Text)}\"");
                sb.AppendLine($"static IResult {helperName}(global::Poly.Runtime.DomainFailure failure)");
                sb.AppendLine("{");
                if (codeMappings.Count > 0) {
                    sb.AppendLine("    switch (failure.Code)");
                    sb.AppendLine("    {");
                    foreach (var mapping in codeMappings) {
                        sb.AppendLine($"        case \"{EscapeViewString(mapping.Code)}\":");
                        sb.AppendLine($"            return global::Poly.Generated.Host.ProblemDetailsTransport.FromDomainFailure(failure, {Arguments(mapping)});");
                    }
                    sb.AppendLine("    }");
                }
                if (kindMappings.Count > 0) {
                    sb.AppendLine("    switch (failure.Kind)");
                    sb.AppendLine("    {");
                    foreach (var mapping in kindMappings) {
                        sb.AppendLine($"        case global::Poly.Runtime.DomainFailureKind.{mapping.Code}:");
                        sb.AppendLine($"            return global::Poly.Generated.Host.ProblemDetailsTransport.FromDomainFailure(failure, {Arguments(mapping)});");
                    }
                    sb.AppendLine("    }");
                }
                sb.AppendLine("    return global::Poly.Generated.Host.ProblemDetailsTransport.FromDomainFailure(failure);");
                sb.AppendLine("}");
                sb.AppendLine();
            }
        }

        foreach (var (domain, view, sources) in views) {
            var names = new NameAllocator([.. routeParameterNames, builderName, appName]);
            var dtoType = $"global::{CSharpEmit.CSharpNamespace(domain.Domain)}.{Escape(view.Name)}";
            if (sources.Count == 0) {
                var noSourceParameters = view.Parameters
                    .Select(parameter => $"{RouteScalarType(parameter.Type.TypeName)} {Escape(parameter.Name)}")
                    .ToList();
                sb.AppendLine(
                    $"{Escape(appName)}.MapGet(\"{EscapeViewString(view.RoutePath)}\", ({string.Join(", ", noSourceParameters)}) => Results.Ok(new {dtoType}()));");
                sb.AppendLine();
                continue;
            }

            var viewProducers = sources
                .Select(source => source.Producer)
                .DistinctBy(producer => producer.Entry.Domain.Name)
                .ToList();
            var factoryNames = new Dictionary<string, string>(StringComparer.Ordinal);
            var dbNames = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var producer in viewProducers) {
                var producerName = producer.Entry.Domain.Name;
                factoryNames[producerName] = names.Unique(FactoryBaseName(producerName));
                dbNames[producerName] = names.Unique("db");
            }

            var routeLambdaParameters = new List<string>();
            foreach (var parameter in view.Parameters)
                routeLambdaParameters.Add($"{RouteScalarType(parameter.Type.TypeName)} {Escape(parameter.Name)}");
            var lambdaParameters = new List<string>(routeLambdaParameters);
            foreach (var producer in viewProducers) {
                lambdaParameters.Add(
                    $"IDbContextFactory<{producer.DbContextType}> {Escape(factoryNames[producer.Entry.Domain.Name])}");
            }
            var tokenName = names.Unique("ct");
            lambdaParameters.Add($"CancellationToken {Escape(tokenName)}");

            sb.AppendLine(
                $"{Escape(appName)}.MapGet(\"{EscapeViewString(view.RoutePath)}\", async ({string.Join(", ", lambdaParameters)}) =>");
            sb.AppendLine("{");
            foreach (var producer in viewProducers) {
                var producerName = producer.Entry.Domain.Name;
                sb.AppendLine(
                    $"    await using var {Escape(dbNames[producerName])} = await {Escape(factoryNames[producerName])}.CreateDbContextAsync({Escape(tokenName)});");
            }
            AppendViewProjection(sb, domain, view, sources, projectionNames[domain.Domain.Name], dbNames, names, tokenName, "    ",
                ViewNotFoundProblem(domain.Domain, view, routeFailures: null));
            sb.AppendLine("});");
            sb.AppendLine();
        }

        foreach (var (domain, routed, planAction, plan) in routedActions) {
            var action = routed.Action;
            var entity = routed.Entity;
            var route = routed.Route;
            var placeholders = ExtractPlaceholders(route.Path);
            var bodyParameters = action.Parameters.Where(parameter =>
                !placeholders.Contains(parameter.Name, StringComparer.Ordinal)).ToList();
            var names = new NameAllocator([
                .. routeParameterNames, builderName, appName,
                .. placeholders, .. bodyParameters.Select(parameter => parameter.Name),
            ]);
            var lambdaParameters = new List<string>();
            var pathBindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var createParameters = RequiredCreateParameters(domain, entity);
            var structures = domain.Analysis?.GetStructure(entity)?.CreateSlots ?? [];
            foreach (var placeholder in placeholders) {
                var actionParameter = action.Parameters.FirstOrDefault(parameter =>
                    string.Equals(parameter.Name, placeholder, StringComparison.Ordinal));
                string typeText;
                if (actionParameter is not null) {
                    typeText = CompositionTypeText(domain.Domain, actionParameter.Type.TypeName, surfaceIndex);
                }
                else {
                    var slot = structures.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, placeholder, StringComparison.Ordinal));
                    if (slot is null)
                        throw new InvalidOperationException(
                            $"Action route '{entity.Name}.{action.Name}' placeholder '{placeholder}' binds no parameter.");
                    typeText = CompositionTypeText(domain.Domain, slot.Type.TypeName, surfaceIndex);
                }
                lambdaParameters.Add($"{typeText} {Escape(placeholder)}");
                pathBindings[placeholder] = Escape(placeholder);
            }
            string? bodyRequestName = null;
            string? bodyTypeText = null;
            Property? bodyParameter = null;
            foreach (var body in bodyParameters) {
                bodyParameter = body;
                bodyTypeText = CompositionTypeText(domain.Domain, body.Type.TypeName, surfaceIndex);
                bodyRequestName = names.Unique("httpRequest");
                lambdaParameters.Add($"global::Microsoft.AspNetCore.Http.HttpRequest {Escape(bodyRequestName)}");
            }
            var compositionName = names.Unique("composition");
            lambdaParameters.Add($"global::Poly.Generated.Host.{plan.ClassName} {Escape(compositionName)}");
            noticesByAction.TryGetValue((domain.Domain.Name, entity.Name, action.Name), out var actionNotices);
            actionNotices ??= [];
            var hubContextVariables = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var hubClass in actionNotices.Select(notice => notice.HubClass).Distinct(StringComparer.Ordinal)) {
                var hubVariable = names.Unique("hub");
                hubContextVariables[hubClass] = hubVariable;
                lambdaParameters.Add($"global::Microsoft.AspNetCore.SignalR.IHubContext<global::Poly.Generated.Host.{hubClass}> {Escape(hubVariable)}");
            }

            DomainView? responseView = null;
            List<CompositionViewSource> responseSources = [];
            var viewProducers = new List<CompositionProducer>();
            var factoryNames = new Dictionary<string, string>(StringComparer.Ordinal);
            var dbNames = new Dictionary<string, string>(StringComparer.Ordinal);
            if (action.Result.Members.Count > 0) {
                responseView = domain.Domain.Views.First(view =>
                    string.Equals(view.Name, action.Result.Members[0].Type.TypeName, StringComparison.Ordinal));
                foreach (var source in responseView.Sources) {
                    var producer = ResolveViewProducer(domain, source, domains);
                    var placeholder = placeholders.FirstOrDefault(candidate =>
                        string.Equals(candidate, source.ParameterName, StringComparison.OrdinalIgnoreCase))
                        ?? source.ParameterName;
                    var variable = pathBindings.FirstOrDefault(pair =>
                        string.Equals(pair.Key, placeholder, StringComparison.OrdinalIgnoreCase)).Value ?? Escape(placeholder);
                    responseSources.Add(new CompositionViewSource(
                        source,
                        producer,
                        variable,
                        $"global::{producer.Namespace}.{Escape(source.Entity)}",
                        Escape(DomainTypeMapping.ToPascalCase(source.KeyField))));
                }
                viewProducers = responseSources
                    .Select(source => source.Producer)
                    .DistinctBy(producer => producer.Entry.Domain.Name)
                    .ToList();
                foreach (var producer in viewProducers) {
                    var producerName = producer.Entry.Domain.Name;
                    factoryNames[producerName] = names.Unique(FactoryBaseName(producerName));
                    dbNames[producerName] = names.Unique("db");
                }
                foreach (var producer in viewProducers) {
                    lambdaParameters.Add(
                        $"IDbContextFactory<{producer.DbContextType}> {Escape(factoryNames[producer.Entry.Domain.Name])}");
                }
            }
            CompositionProducer? transactionProducer = null;
            string? transactionFactoryName = null;
            string? transactionDbName = null;
            string? transactionName = null;
            string? transactionScopeName = null;
            if (planAction.MayMutate && responseView is not null && responseSources.Count > 0
                && planAction.MutatingAdapters.Count > 0) {
                var coordinatorAdapter = planAction.MutatingAdapters
                    .OrderBy(adapter => dbNames.ContainsKey(adapter.Producer.Domain.Name) ? 0 : 1)
                    .ThenBy(adapter => adapter.Producer.Domain.Name, StringComparer.Ordinal)
                    .ThenBy(adapter => adapter.InterfaceName, StringComparer.Ordinal)
                    .First();
                transactionProducer = ProducerFromEntry(coordinatorAdapter.Producer);
                var coordinatorName = transactionProducer.Entry.Domain.Name;
                if (!factoryNames.TryGetValue(coordinatorName, out var existingFactory)) {
                    existingFactory = names.Unique(FactoryBaseName(coordinatorName));
                    factoryNames[coordinatorName] = existingFactory;
                    lambdaParameters.Add(
                        $"IDbContextFactory<{transactionProducer.DbContextType}> {Escape(existingFactory)}");
                }
                transactionFactoryName = existingFactory;
                transactionDbName = names.Unique("txDb");
                transactionName = names.Unique("tx");
                transactionScopeName = names.Unique("txScope");
                if (dbNames.ContainsKey(coordinatorName))
                    dbNames[coordinatorName] = transactionDbName;
            }
            string? principalContextName = null;
            string? principalMapperName = null;
            if (planAction.NeedsPrincipal) {
                principalContextName = names.Unique("httpContext");
                principalMapperName = names.Unique("principalMapper");
                lambdaParameters.Add($"global::Microsoft.AspNetCore.Http.HttpContext {Escape(principalContextName)}");
                lambdaParameters.Add($"global::Poly.Generated.Host.IPrincipalMapper {Escape(principalMapperName)}");
            }
            var tokenNameAction = names.Unique("ct");
            lambdaParameters.Add($"CancellationToken {Escape(tokenNameAction)}");

            var mapCall = MapMethodCall(route.Method);
            sb.AppendLine(
                $"{Escape(appName)}.{mapCall}(\"{EscapeViewString(route.Path)}\", async ({string.Join(", ", lambdaParameters)}) =>");
            sb.AppendLine("{");
            if (planAction.NeedsPrincipal) {
                sb.AppendLine(
                    $"    var __principal = {Escape(principalMapperName!)}.Map({Escape(principalContextName!)}.User);");
            }
            if (bodyParameter is not null && bodyRequestName is not null && bodyTypeText is not null) {
                var bodyResultName = names.Unique("bodyResult");
                var members = BodyMembers(domain.Domain, bodyParameter.Type.TypeName)
                    .Select(member =>
                        $"new global::Poly.Generated.Host.ProblemDetailsTransport.BodyMember(\"{EscapeViewString(member.JsonName)}\", \"{EscapeViewString(member.ElementName)}\", {(member.Required ? "true" : "false")})")
                    .ToList();
                var memberList = members.Count == 0 ? "[]" : $"[{string.Join(", ", members)}]";
                sb.AppendLine($"    var {Escape(bodyResultName)} = await global::Poly.Generated.Host.ProblemDetailsTransport.ReadJsonBodyAsync<{bodyTypeText}>(");
                sb.AppendLine($"        {Escape(bodyRequestName)}, \"{EscapeViewString(domain.Domain.Name)}\", \"{EscapeViewString(bodyParameter.Name)}\", {memberList}, {Escape(tokenNameAction)}).ConfigureAwait(false);");
                sb.AppendLine($"    if ({Escape(bodyResultName)}.Failure is not null)");
                sb.AppendLine($"        return global::Poly.Generated.Host.ProblemDetailsTransport.FromDomainFailure({Escape(bodyResultName)}.Failure);");
                sb.AppendLine($"    var {Escape(bodyParameter.Name)} = {Escape(bodyResultName)}.Value;");
            }
            if (transactionProducer is not null) {
                sb.AppendLine(
                    $"    await using var {Escape(transactionDbName!)} = await {Escape(transactionFactoryName!)}.CreateDbContextAsync({Escape(tokenNameAction)}).ConfigureAwait(false);");
                sb.AppendLine(
                    $"    await using var {Escape(transactionName!)} = await {Escape(transactionDbName!)}.Database.BeginTransactionAsync({Escape(tokenNameAction)}).ConfigureAwait(false);");
                sb.AppendLine(
                    $"    using var {Escape(transactionScopeName!)} = global::Poly.Runtime.WorkspaceTransactionScope.Enter({Escape(transactionName!)}.GetDbTransaction());");
            }
            var callArguments = new List<string>();
            foreach (var create in createParameters)
                callArguments.Add(Escape(create.Name));
            foreach (var parameter in action.Parameters)
                callArguments.Add(Escape(parameter.Name));
            if (planAction.NeedsPrincipal)
                callArguments.Add("__principal: __principal");
            callArguments.Add(Escape(tokenNameAction));
            var resultName = names.Unique("result");
            sb.AppendLine(
                $"    var {Escape(resultName)} = await {Escape(compositionName)}.{planAction.MethodName}({string.Join(", ", callArguments)}).ConfigureAwait(false);");
            sb.AppendLine($"    if (!{Escape(resultName)}.IsSuccess)");
            var failureCall = failureHelpers.TryGetValue((domain.Domain.Name, entity.Name, action.Name), out var helper)
                ? helper
                : "global::Poly.Generated.Host.ProblemDetailsTransport.FromDomainFailure";
            if (transactionProducer is not null) {
                sb.AppendLine("    {");
                sb.AppendLine($"        await global::Poly.Runtime.PolyRuntimeStorage.RollbackQuietlyAsync({Escape(transactionName!)}).ConfigureAwait(false);");
                sb.AppendLine($"        {Escape(transactionDbName!)}.ChangeTracker.Clear();");
                sb.AppendLine($"        return {failureCall}({Escape(resultName)}.Error!);");
                sb.AppendLine("    }");
            }
            else {
                sb.AppendLine($"        return {failureCall}({Escape(resultName)}.Error!);");
            }
            var inputBindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var create in createParameters)
                inputBindings[create.Name] = Escape(create.Name);
            foreach (var parameter in action.Parameters)
                inputBindings[parameter.Name] = Escape(parameter.Name);
            if (responseView is null) {
                AppendHubNoticeCalls(sb, "    ", actionNotices, hubContextVariables, inputBindings,
                    responseView: null, resultExpression: null, publishName);
                sb.AppendLine("    return Results.NoContent();");
            }
            else {
                var dtoType = $"global::{CSharpEmit.CSharpNamespace(domain.Domain)}.{Escape(responseView.Name)}";
                if (responseSources.Count == 0) {
                    AppendHubNoticeCalls(sb, "    ", actionNotices, hubContextVariables, inputBindings,
                        responseView, resultExpression: null, publishName);
                    sb.AppendLine($"    return Results.Ok(new {dtoType}());");
                }
                else {
                    foreach (var producer in viewProducers) {
                        var producerName = producer.Entry.Domain.Name;
                        if (transactionProducer is not null
                            && string.Equals(producerName, transactionProducer.Entry.Domain.Name, StringComparison.Ordinal))
                            continue;
                        sb.AppendLine(
                            $"    await using var {Escape(dbNames[producerName])} = await {Escape(factoryNames[producerName])}.CreateDbContextAsync({Escape(tokenNameAction)}).ConfigureAwait(false);");
                        if (transactionProducer is not null) {
                            var joinFailureName = names.Unique("joinFailure");
                            sb.AppendLine(
                                $"    var {Escape(joinFailureName)} = global::Poly.Runtime.PolyRuntimeStorage.RequireAmbientTransaction({Escape(dbNames[producerName])}, \"{EscapeViewString(responseView.Name)}\");");
                            sb.AppendLine($"    if ({Escape(joinFailureName)} is not null)");
                            sb.AppendLine("    {");
                            sb.AppendLine($"        await global::Poly.Runtime.PolyRuntimeStorage.RollbackQuietlyAsync({Escape(transactionName!)}).ConfigureAwait(false);");
                            sb.AppendLine($"        {Escape(transactionDbName!)}.ChangeTracker.Clear();");
                            sb.AppendLine($"        return global::Poly.Generated.Host.ProblemDetailsTransport.FromDomainFailure({Escape(joinFailureName)});");
                            sb.AppendLine("    }");
                        }
                    }
                    AppendViewProjection(sb, domain, responseView, responseSources, projectionNames[domain.Domain.Name], dbNames, names, tokenNameAction, "    ",
                        ViewNotFoundProblem(domain.Domain, responseView, routed.Route.Failures),
                        transactionName, transactionDbName,
                        (projection, indent, resultExpression) => AppendHubNoticeCalls(
                            projection, indent, actionNotices, hubContextVariables, inputBindings,
                            responseView, resultExpression, publishName));
                }
            }
            var routeChain = planAction.NeedsPrincipal
                ? ".RequireAuthorization().WithMetadata(new global::Poly.Generated.Host.HostAuthorizationFailure("
                  + (planAction.UnauthenticatedCode is null ? "null" : $"\"{EscapeViewString(planAction.UnauthenticatedCode)}\"") + ", "
                  + (planAction.ForbiddenCode is null ? "null" : $"\"{EscapeViewString(planAction.ForbiddenCode)}\"") + "))"
                : "";
            sb.AppendLine($"}}){(routeChain.Length == 0 ? "" : routeChain)};");
            sb.AppendLine();
        }
        foreach (var (hubDomain, hub, hubClass) in hubs) {
            var mapHub = $"{Escape(appName)}.MapHub<global::Poly.Generated.Host.{hubClass}>(\"{EscapeViewString(hub.Path)}\")";
            if (HubAuthorizationFacts.UsesActor(hub)) {
                var policyNames = HubAuthorizationFacts.PolicyNames(hubDomain.Domain, hub.Requires);
                var authorization = policyNames.Count == 0
                    ? ".RequireAuthorization()"
                    : ".RequireAuthorization(" + string.Join(", ", policyNames.Select(name => $"\"{EscapeViewString(name)}\"")) + ")";
                var unauthenticatedCode = HubAuthorizationFacts.ConnectUnauthenticatedCode(hubDomain.Domain, hub);
                var forbiddenCode = HubAuthorizationFacts.ConnectForbiddenCode(hubDomain.Domain, hub);
                var metadata = forbiddenCode is null
                    ? $"new global::Poly.Generated.Host.HostAuthorizationFailure(\"{EscapeViewString(unauthenticatedCode)}\", null)"
                    : $"new global::Poly.Generated.Host.HostAuthorizationFailure(\"{EscapeViewString(unauthenticatedCode)}\", \"{EscapeViewString(forbiddenCode)}\")";
                mapHub += authorization + $".WithMetadata({metadata})";
            }
            sb.AppendLine(mapHub + ";");
        }
        if (hubs.Count > 0)
            sb.AppendLine();
        foreach (var (domain, port) in ports) {
            foreach (var operation in port.Operations) {
                EmitPortRoute(sb, domain, port, operation, Escape(appName));
                sb.AppendLine();
            }
        }
        sb.AppendLine($"return {Escape(appName)};");

        var result = new StringBuilder();
        result.Append(header);
        result.AppendLine("namespace Poly.Generated.Host;");
        result.AppendLine();
        result.AppendLine("public static class CompositionHost");
        result.AppendLine("{");
        result.AppendLine("    public static global::Microsoft.AspNetCore.Builder.WebApplication Build(");
        result.AppendLine("        string[] args,");
        result.AppendLine($"        global::System.Action<global::Microsoft.Extensions.DependencyInjection.IServiceCollection>? {Escape(configureServicesName)} = null)");
        result.AppendLine("    {");
        var bodyLines = sb.ToString().ReplaceLineEndings("\n").Split('\n');
        for (var index = 0; index < bodyLines.Length; index++) {
            if (index == bodyLines.Length - 1 && bodyLines[index].Length == 0)
                break;
            var line = bodyLines[index];
            if (line.Length > 0)
                result.Append("        ");
            result.AppendLine(line);
        }
        result.AppendLine("    }");
        result.AppendLine();
        result.AppendLine("    public static void Run(string[] args)");
        result.AppendLine("    {");
        result.AppendLine("        Build(args).Run();");
        result.AppendLine("    }");
        result.AppendLine("}");
        return result.ToString();
    }

    private static string EmitCompositionProgram() => """
        // <auto-generated/>

        #nullable enable

        global::Poly.Generated.Host.CompositionHost.Run(args);
        """;

    private static string PortTypeText(Domain domain, string typeName) =>
        $"global::{CSharpEmit.CSharpNamespace(domain)}.{Escape(typeName)}";

    private static string PortParameterTypeText(
        DomainEntry domain, string typeName, IReadOnlyList<string> placeholders, string parameterName) =>
        placeholders.Contains(parameterName, StringComparer.Ordinal)
            ? RouteScalarType(typeName)
            : PortTypeText(domain.Domain, typeName);

    private static void EmitPortRoute(
        StringBuilder sb,
        DomainEntry domain,
        DomainPort port,
        PortOperation operation,
        string appName) {
        var placeholders = ExtractPlaceholders(operation.Path);
        var body = operation.Parameters.FirstOrDefault(parameter =>
            !placeholders.Contains(parameter.Name, StringComparer.Ordinal));
        var names = new NameAllocator(operation.Parameters.Select(parameter => parameter.Name));
        var portVariable = names.Unique("port");
        var tokenVariable = names.Unique("ct");
        var lambdaParameters = new List<string>();
        foreach (var placeholder in placeholders) {
            var parameter = operation.Parameters.First(parameter =>
                string.Equals(parameter.Name, placeholder, StringComparison.Ordinal));
            lambdaParameters.Add($"{RouteScalarType(parameter.Type.TypeName)} {Escape(placeholder)}");
        }
        if (body is not null) {
            lambdaParameters.Add(
                $"[global::Microsoft.AspNetCore.Mvc.FromBody] {PortTypeText(domain.Domain, body.Type.TypeName)}? {Escape(body.Name)}");
        }
        lambdaParameters.Add($"global::Poly.Generated.Host.{PortInterfaceName(port.Name)} {Escape(portVariable)}");
        lambdaParameters.Add($"CancellationToken {Escape(tokenVariable)}");
        var mapCall = MapMethodCall(operation.Method);
        sb.AppendLine(
            $"{appName}.{mapCall}(\"{EscapeViewString(operation.Path)}\", async ({string.Join(", ", lambdaParameters)}) =>");
        sb.AppendLine("{");
        if (body is not null) {
            var validationVariable = names.Unique("validation");
            sb.AppendLine(
                $"    var {Escape(validationVariable)} = global::Poly.Generated.Host.{PortValidationName(port.Name)}.Validate{operation.Name}({Escape(body.Name)});");
            sb.AppendLine($"    if ({Escape(validationVariable)} is not null)");
            sb.AppendLine(
                $"        return global::Poly.Generated.Host.ProblemDetailsTransport.FromDomainFailure({Escape(validationVariable)});");
        }
        var resultVariable = names.Unique("result");
        var callArguments = operation.Parameters
            .Select(parameter => string.Equals(parameter.Name, body?.Name, StringComparison.Ordinal)
                ? $"{Escape(parameter.Name)}!"
                : Escape(parameter.Name))
            .Append(Escape(tokenVariable));
        sb.AppendLine(
            $"    var {Escape(resultVariable)} = await {Escape(portVariable)}.{Escape(DomainTypeMapping.ToPascalCase(operation.Name))}Async({string.Join(", ", callArguments)}).ConfigureAwait(false);");
        sb.AppendLine($"    if (!{Escape(resultVariable)}.IsSuccess)");
        sb.AppendLine(
            $"        return global::Poly.Generated.Host.ProblemDetailsTransport.FromDomainFailure({Escape(resultVariable)}.Error!);");
        sb.AppendLine($"    return Results.Ok({Escape(resultVariable)}.Value);");
        sb.AppendLine("});");
    }

    private static string EmitCompositionPorts(IReadOnlyList<DomainEntry> domains) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("namespace Poly.Generated.Host;");
        sb.AppendLine();
        foreach (var domain in domains) {
            foreach (var port in domain.Domain.Ports) {
                var interfaceName = PortInterfaceName(port.Name);
                var fallbackName = PortFallbackName(port.Name);
                var validationName = PortValidationName(port.Name);
                var operations = port.Operations
                    .Select(operation => {
                        var placeholders = ExtractPlaceholders(operation.Path);
                        var methodTokens = new NameAllocator(operation.Parameters.Select(parameter => parameter.Name));
                        var ctName = methodTokens.Unique("ct");
                        var parameterList = operation.Parameters
                            .Select(parameter =>
                                $"{PortParameterTypeText(domain, parameter.Type.TypeName, placeholders, parameter.Name)} {Escape(parameter.Name)}")
                            .Append($"global::System.Threading.CancellationToken {Escape(ctName)} = default")
                            .ToList();
                        var resultType = PortTypeText(domain.Domain, operation.ResultType.TypeName);
                        var methodName = $"{Escape(DomainTypeMapping.ToPascalCase(operation.Name))}Async";
                        return (Operation: operation, Placeholders: placeholders, ParameterList: parameterList,
                            ResultType: resultType, MethodName: methodName, TokenName: ctName);
                    })
                    .ToList();

                sb.AppendLine($"public interface {interfaceName}");
                sb.AppendLine("{");
                foreach (var item in operations) {
                    sb.AppendLine(
                        $"    global::System.Threading.Tasks.Task<global::Poly.Runtime.DomainResult<{item.ResultType}>> {item.MethodName}({string.Join(", ", item.ParameterList)});");
                }
                sb.AppendLine("}");
                sb.AppendLine();

                sb.AppendLine($"internal sealed class {fallbackName} : {interfaceName}");
                sb.AppendLine("{");
                foreach (var item in operations) {
                    var operation = item.Operation;
                    sb.AppendLine(
                        $"    public global::System.Threading.Tasks.Task<global::Poly.Runtime.DomainResult<{item.ResultType}>> {item.MethodName}({string.Join(", ", item.ParameterList)}) =>");
                    sb.AppendLine(
                        $"        global::System.Threading.Tasks.Task.FromResult(global::Poly.Runtime.DomainResult<{item.ResultType}>.Failure(");
                    sb.AppendLine(
                        $"            global::Poly.Runtime.DomainFailure.MissingHandler(\"No in-process implementation is registered for port '{EscapeViewString(port.Name)}' operation '{EscapeViewString(operation.Name)}'.\", \"{EscapeViewString(domain.Domain.Name)}.{EscapeViewString(port.Name)}.{EscapeViewString(operation.Name)}\", null, \"{EscapeViewString(domain.Domain.Name)}.{EscapeViewString(port.Name)}.{EscapeViewString(operation.Name)}.MissingHandler\")));");
                }
                sb.AppendLine("}");
                sb.AppendLine();

                sb.AppendLine($"internal static class {validationName}");
                sb.AppendLine("{");
                foreach (var item in operations) {
                    var operation = item.Operation;
                    var body = operation.Parameters.FirstOrDefault(parameter =>
                        !item.Placeholders.Contains(parameter.Name, StringComparer.Ordinal));
                    if (body is null)
                        continue;
                    var bodyType = PortTypeText(domain.Domain, body.Type.TypeName);
                    var valueType = domain.Domain.Types.OfType<Poly.DomainModeling.Ontology.ValueType>().First(type =>
                        string.Equals(type.Name, body.Type.TypeName, StringComparison.Ordinal));
                    sb.AppendLine(
                        $"    internal static global::Poly.Runtime.DomainFailure? Validate{operation.Name}({bodyType}? request)");
                    sb.AppendLine("    {");
                    sb.AppendLine("        if (request is null)");
                    sb.AppendLine(
                        $"            return global::Poly.Runtime.DomainFailure.Required(\"A request body is required.\", \"{EscapeViewString(domain.Domain.Name)}.{EscapeViewString(port.Name)}.{EscapeViewString(operation.Name)}\", null, \"{EscapeViewString(domain.Domain.Name)}.{EscapeViewString(port.Name)}.{EscapeViewString(operation.Name)}.Required\");");
                    foreach (var property in valueType.Properties) {
                        var member = Escape(DomainTypeMapping.ToPascalCase(property.Name));
                        var clrType = ContractValueShape.IsBuiltInClrType(property.Type.TypeName)
                            ? ContractValueShape.ClrTypeName(property.Type.TypeName)
                            : property.Type.TypeName;
                        var path = $"{domain.Domain.Name}.{port.Name}.{operation.Name}.{property.Name}";
                        var elementPath = $"{port.Name}.{operation.Name}.{property.Name}";
                        if (clrType is "string" or "byte[]") {
                            sb.AppendLine($"        if (request.{member} is null)");
                            sb.AppendLine(
                                $"            return global::Poly.Runtime.DomainFailure.Required(\"'{property.Name}' is required.\", \"{EscapeViewString(elementPath)}\", \"{EscapeViewString(property.Name)}\", \"{EscapeViewString(path)}.Required\");");
                        }
                        foreach (var constraint in property.Constraints) {
                            switch (constraint) {
                                case LengthConstraint length when clrType == "string": {
                                    var condition = new List<string>();
                                    if (length.MinLength > 0)
                                        condition.Add($"request.{member}.Length < {length.MinLength}");
                                    condition.Add($"request.{member}.Length > {length.MaxLength}");
                                    sb.AppendLine($"        if ({string.Join(" || ", condition)})");
                                    sb.AppendLine(
                                        $"            return global::Poly.Runtime.DomainFailure.Length(\"'{property.Name}' length is out of range.\", \"{EscapeViewString(elementPath)}\", \"{EscapeViewString(property.Name)}\", \"{EscapeViewString(path)}.Length\");");
                                    break;
                                }
                                case PatternConstraint pattern when clrType == "string":
                                    sb.AppendLine(
                                        $"        if (!global::System.Text.RegularExpressions.Regex.IsMatch(request.{member}, \"{EscapeViewString(Poly.DomainModeling.Lowering.ConstraintRules.DomainPattern(pattern.Pattern))}\", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant))");
                                    sb.AppendLine(
                                        $"            return global::Poly.Runtime.DomainFailure.Pattern(\"'{property.Name}' has an invalid format.\", \"{EscapeViewString(elementPath)}\", \"{EscapeViewString(property.Name)}\", \"{EscapeViewString(path)}.Pattern\");");
                                    break;
                                case RangeConstraint range when clrType is "long" or "int" or "decimal" or "double" or "float": {
                                    if (range.Minimum is { } minimum) {
                                        sb.AppendLine(
                                            $"        if (request.{member} < {NumericLiteral(minimum, clrType)})");
                                        sb.AppendLine(
                                            $"            return global::Poly.Runtime.DomainFailure.Range(\"'{property.Name}' is below its minimum.\", \"{EscapeViewString(elementPath)}\", \"{EscapeViewString(property.Name)}\", \"{EscapeViewString(path)}.Range\");");
                                    }
                                    if (range.Maximum is { } maximum) {
                                        sb.AppendLine(
                                            $"        if (request.{member} > {NumericLiteral(maximum, clrType)})");
                                        sb.AppendLine(
                                            $"            return global::Poly.Runtime.DomainFailure.Range(\"'{property.Name}' is above its maximum.\", \"{EscapeViewString(elementPath)}\", \"{EscapeViewString(property.Name)}\", \"{EscapeViewString(path)}.Range\");");
                                    }
                                    break;
                                }
                            }
                        }
                    }
                    sb.AppendLine("        return null;");
                    sb.AppendLine("    }");
                    sb.AppendLine();
                }
                sb.AppendLine("}");
                sb.AppendLine();
            }
        }
        return sb.ToString().TrimEnd() + "\n";
    }

    private static string NumericLiteral(object value, string clrType) {
        var text = Poly.DomainModeling.Ontology.NumberText.Format(value);
        return clrType switch {
            "long" => text + "L",
            "decimal" => text + "m",
            "double" => text + "d",
            "float" => text + "f",
            _ => text,
        };
    }

    private static bool IsPrincipalType(Poly.AbstractSyntax.Node? typeReference) => typeReference switch {
        NamedTypeReference { TypeName: "Principal", Namespace: "Poly.Runtime" } => true,
        NamedTypeReference { FullName: "Poly.Runtime.Principal" } => true,
        TypeReference { TypeName: "Poly.Runtime.Principal" } => true,
        OptionalTypeReference optional => IsPrincipalType(optional.InnerType),
        _ => false,
    };

    private static bool ModuleMethodNeedsPrincipal(DomainEntry entry, string entityName, string methodName) {
        if (entry.Catalog is null)
            return false;
        foreach (var type in CatalogTypes(entry.Catalog)) {
            if (!string.Equals(type.Name, entityName, StringComparison.Ordinal))
                continue;
            foreach (var method in type.Methods ?? []) {
                if (!string.Equals(method.Name, methodName, StringComparison.Ordinal))
                    continue;
                if (method.Parameters?.Any(parameter => IsPrincipalType(parameter.TypeReference)) == true)
                    return true;
            }
        }
        return false;
    }

    private static (string? Unauth, string? Forbid) AuthFailureCodes(
        DomainEntry entry, string entityName, string methodName) {
        if (entry.Catalog is null)
            return (null, null);
        string? unauth = null;
        string? forbid = null;
        foreach (var type in CatalogTypes(entry.Catalog)) {
            if (!string.Equals(type.Name, entityName, StringComparison.Ordinal))
                continue;
            foreach (var method in type.Methods ?? []) {
                if (method.Body is null || !string.Equals(method.Name, methodName, StringComparison.Ordinal))
                    continue;
                Walk(method.Body);
            }
        }
        return (unauth, forbid);
        void Walk(Poly.AbstractSyntax.Node? node) {
            if (node is null)
                return;
            if (node is Invoke {
                    Delegate: Member { Value: var target, MemberName: var kindName },
                    Arguments: { Length: 4 } arguments
                }
                && arguments[3] is Constant { Value: string code }
                && IsFailureFactoryCall(target, kindName)
                && code.StartsWith($"{entry.Domain.Name}.", StringComparison.Ordinal)) {
                if (kindName == "Unauthenticated")
                    unauth ??= code;
                else if (kindName == "Forbidden")
                    forbid ??= code;
            }
            foreach (var child in node.Children)
                Walk(child);
        }
    }

    private static bool IsFailureFactoryCall(Poly.AbstractSyntax.Node target, string kindName) {
        var typeName = target switch {
            TypeReference reference => reference.TypeName,
            NamedTypeReference named => named.FullName,
            _ => null,
        };
        return typeName is "Poly.Runtime.DomainFailure" or "DomainFailure"
            && Enum.TryParse<Poly.DomainModeling.Lowering.FailureKind>(kindName, ignoreCase: false, out _);
    }

    private static HashSet<string> InvokedActionNames(IEnumerable<Effect> effects) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Walk(Effect effect) {
            if (effect is InvokeActionEffect invoke)
                names.Add(invoke.ActionName);
            foreach (var child in effect.Children) {
                if (child is Effect nested)
                    Walk(nested);
            }
        }
        foreach (var effect in effects)
            Walk(effect);
        return names;
    }

    private static string EmitHostAuthorization() => """
        // <auto-generated/>

        #nullable enable

        using Microsoft.AspNetCore.Authentication;
        using Microsoft.AspNetCore.Authorization;
        using Microsoft.AspNetCore.Authorization.Policy;
        using Microsoft.AspNetCore.Http;
        using Microsoft.Extensions.DependencyInjection;

        namespace Poly.Generated.Host;

        public sealed record HostAuthorizationFailure(string? UnauthenticatedCode, string? ForbiddenCode);

        public interface IPrincipalMapper
        {
            global::Poly.Runtime.Principal? Map(global::System.Security.Claims.ClaimsPrincipal user);
        }

        public sealed class DefaultPrincipalMapper : IPrincipalMapper
        {
            public global::Poly.Runtime.Principal? Map(global::System.Security.Claims.ClaimsPrincipal user) =>
                HostAuthorization.ToPrincipal(user);
        }

        public static class HostAuthorization
        {
            public static global::Poly.Runtime.Principal? ToPrincipal(global::System.Security.Claims.ClaimsPrincipal user)
            {
                if (user?.Identity?.IsAuthenticated != true)
                    return null;
                var id = user.FindFirst(global::System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                    ?? user.FindFirst("sub")?.Value;
                if (string.IsNullOrWhiteSpace(id))
                    return null;
                var roles = new global::System.Collections.Generic.List<string>();
                foreach (var claim in user.Claims)
                {
                    if (claim.Type == global::System.Security.Claims.ClaimTypes.Role || claim.Type == "role")
                        roles.Add(claim.Value);
                }
                var claims = new global::System.Collections.Generic.Dictionary<string, string>(global::System.StringComparer.Ordinal);
                foreach (var claim in user.Claims)
                {
                    if (claim.Type == global::System.Security.Claims.ClaimTypes.Role || claim.Type == "role")
                        continue;
                    if (claim.Type is global::System.Security.Claims.ClaimTypes.NameIdentifier or "sub")
                        continue;
                    if (!claim.Type.Contains('/'))
                        claims.TryAdd(claim.Type, claim.Value);
                }
                foreach (var claim in user.Claims)
                {
                    if (claim.Type == global::System.Security.Claims.ClaimTypes.Role || claim.Type == "role")
                        continue;
                    if (claim.Type is global::System.Security.Claims.ClaimTypes.NameIdentifier or "sub")
                        continue;
                    var slash = claim.Type.LastIndexOf('/');
                    if (slash >= 0 && slash + 1 < claim.Type.Length)
                        claims.TryAdd(claim.Type[(slash + 1)..], claim.Value);
                }
                return new global::Poly.Runtime.Principal(id, roles, claims);
            }
        }

        public sealed class HostAuthorizationMiddlewareResultHandler : IAuthorizationMiddlewareResultHandler
        {
            public async global::System.Threading.Tasks.Task HandleAsync(
                RequestDelegate next,
                HttpContext context,
                AuthorizationPolicy policy,
                PolicyAuthorizationResult authorizeResult)
            {
                if (authorizeResult.Challenged || authorizeResult.Forbidden)
                {
                    var failure = context.GetEndpoint()?.Metadata.GetMetadata<HostAuthorizationFailure>();
                    if (failure is null)
                    {
                        await new AuthorizationMiddlewareResultHandler().HandleAsync(next, context, policy, authorizeResult).ConfigureAwait(false);
                        return;
                    }
                    var challenged = authorizeResult.Challenged;
                    if (!challenged && authorizeResult.AuthorizationFailure is { } authorizationFailure)
                    {
                        foreach (var reason in authorizationFailure.FailureReasons)
                        {
                            if (reason.Message.EndsWith(".Unauthenticated", global::System.StringComparison.Ordinal))
                            {
                                challenged = true;
                                break;
                            }
                        }
                    }
                    if (challenged)
                        await context.ChallengeAsync().ConfigureAwait(false);
                    else
                        await context.ForbidAsync().ConfigureAwait(false);
                    var status = global::Poly.Runtime.DomainFailureStatus.Http(
                        challenged
                            ? global::Poly.Runtime.DomainFailureKind.Unauthenticated
                            : global::Poly.Runtime.DomainFailureKind.Forbidden);
                    var code = challenged
                        ? failure?.UnauthenticatedCode ?? "Unauthenticated"
                        : failure?.ForbiddenCode ?? "Forbidden";
                    var title = challenged ? "Unauthorized" : "Forbidden";
                    context.Response.StatusCode = status;
                    var domainFailure = challenged
                        ? global::Poly.Runtime.DomainFailure.Unauthenticated(title, null, null, code)
                        : global::Poly.Runtime.DomainFailure.Forbidden(title, null, null, code);
                    await new global::Poly.Generated.Host.FailureProblem(domainFailure, status, title,
                        new global::System.Collections.Generic.Dictionary<string, object?> { ["code"] = code },
                        null, ProblemDetailsTransport.Localize, ProblemDetailsTransport.Titles)
                        .ExecuteAsync(context).ConfigureAwait(false);
                    return;
                }
                await next(context).ConfigureAwait(false);
            }
        }
        """;

    /// <summary>
    /// #1982: installs the failure localizers of the workspace's domains that author messages. A failure is
    /// localized by its own domain's <c>FailureMessages</c>, found by the domain prefix of its code; the title
    /// is the first domain's localized title for the kind.
    /// </summary>
    private static void AppendFailureLocalizers(StringBuilder sb, string app, IEnumerable<Domain> domains) {
        var localized = domains
            .DistinctBy(domain => domain.Name, StringComparer.Ordinal)
            .OrderBy(domain => domain.Name, StringComparer.Ordinal)
            .Select(domain => (Domain: domain, Type: FailureMessageCatalogLowering.BuildType(domain)))
            .Where(entry => entry.Type is not null)
            .Select(entry => (entry.Domain, TypeName: $"global::{CSharpEmit.CSharpNamespace(entry.Domain)}.{Escape(entry.Type!.Name)}"))
            .ToList();
        if (localized.Count == 0)
            return;
        sb.AppendLine("global::Poly.Generated.Host.ProblemDetailsTransport.Localize = static (failure, culture) =>");
        foreach (var (domain, typeName) in localized)
            sb.AppendLine($"    failure.Code.StartsWith(\"{EscapeViewString(domain.Name)}.\", global::System.StringComparison.Ordinal) ? {typeName}.Localize(failure, culture) :");
        sb.AppendLine("    failure.MessageTemplate is { } template ? global::Poly.Runtime.FailureMessageFormat.Format(template, failure.Arguments, culture) ?? failure.Message : failure.Message;");
        var titled = localized.Where(entry => entry.Domain.MessageCatalogs.Count > 0).ToList();
        if (titled.Count > 0)
            sb.AppendLine("global::Poly.Generated.Host.ProblemDetailsTransport.Titles = static (kind, culture) => "
                + string.Join(" ?? ", titled.Select(entry => $"{entry.TypeName}.Title(kind, culture)")) + ";");

        // A request's Accept-Language picks the culture among the catalogs' cultures, the first catalog's locale
        // the default, as the single-domain host does.
        var cultures = new List<string>();
        foreach (var catalog in localized.SelectMany(entry => entry.Domain.MessageCatalogs))
            foreach (var culture in catalog.Cultures.Prepend(catalog.Locale))
                if (!cultures.Contains(culture, StringComparer.OrdinalIgnoreCase))
                    cultures.Add(culture);
        if (cultures.Count > 0) {
            var supported = string.Join(", ", cultures.Select(culture => $"\"{EscapeViewString(culture)}\""));
            sb.AppendLine($"{app}.UseRequestLocalization(new global::Microsoft.AspNetCore.Builder.RequestLocalizationOptions()"
                + $".SetDefaultCulture(\"{EscapeViewString(cultures[0])}\").AddSupportedCultures({supported}).AddSupportedUICultures({supported}));");
        }
    }

    private static string EmitProblemDetailsTransport() => """
        // <auto-generated/>

        #nullable enable

        namespace Poly.Generated.Host;

        public static class ProblemDetailsTransport
        {
            public sealed record BodyMember(string JsonName, string ElementName, bool Required);

            public readonly record struct JsonBodyResult<T>(T Value, global::Poly.Runtime.DomainFailure? Failure);

            private static readonly global::System.Text.Json.JsonSerializerOptions JsonOptions = CreateJsonOptions();

            private static global::System.Text.Json.JsonSerializerOptions CreateJsonOptions()
            {
                var options = new global::System.Text.Json.JsonSerializerOptions(global::System.Text.Json.JsonSerializerDefaults.Web);
                options.Converters.Add(new global::System.Text.Json.Serialization.JsonStringEnumConverter());
                return options;
            }

            public static async global::System.Threading.Tasks.Task<JsonBodyResult<T>> ReadJsonBodyAsync<T>(
                global::Microsoft.AspNetCore.Http.HttpRequest request,
                string domain,
                string parameter,
                global::System.Collections.Generic.IReadOnlyList<BodyMember> members,
                global::System.Threading.CancellationToken ct)
            {
                using var reader = new global::System.IO.StreamReader(request.Body, global::System.Text.Encoding.UTF8);
                var text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(text))
                {
                    return new JsonBodyResult<T>(default!, global::Poly.Runtime.DomainFailure.Required(
                        "A request body is required.", parameter, null, domain + "." + parameter + ".Required"));
                }
                try
                {
                    using var document = global::System.Text.Json.JsonDocument.Parse(text);
                    var root = document.RootElement;
                    if (root.ValueKind is global::System.Text.Json.JsonValueKind.Null or global::System.Text.Json.JsonValueKind.Undefined)
                    {
                        return new JsonBodyResult<T>(default!, global::Poly.Runtime.DomainFailure.Required(
                            "A request body is required.", parameter, null, domain + "." + parameter + ".Required"));
                    }
                    if (root.ValueKind == global::System.Text.Json.JsonValueKind.Object)
                    {
                        foreach (var member in members)
                        {
                            if (!member.Required || HasJsonProperty(root, member.JsonName))
                                continue;
                            var elementPath = parameter + "." + member.ElementName;
                            return new JsonBodyResult<T>(default!, global::Poly.Runtime.DomainFailure.Required(
                                "'" + member.ElementName + "' is required.", elementPath, null, domain + "." + elementPath + ".Required"));
                        }
                    }
                    try
                    {
                        var configured = request.HttpContext.RequestServices.GetService(
                            typeof(global::Microsoft.Extensions.Options.IOptions<global::Microsoft.AspNetCore.Http.Json.JsonOptions>))
                            as global::Microsoft.Extensions.Options.IOptions<global::Microsoft.AspNetCore.Http.Json.JsonOptions>;
                        var options = configured?.Value.SerializerOptions ?? JsonOptions;
                        var value = global::System.Text.Json.JsonSerializer.Deserialize<T>(root, options);
                        if (value is null)
                        {
                            return new JsonBodyResult<T>(default!, global::Poly.Runtime.DomainFailure.Required(
                                "A request body is required.", parameter, null, domain + "." + parameter + ".Required"));
                        }
                        return new JsonBodyResult<T>(value, null);
                    }
                    catch (global::System.Text.Json.JsonException ex)
                    {
                        var propertyName = JsonErrorProperty(ex.Path);
                        var member = propertyName is null ? null : FindBodyMember(members, propertyName);
                        if (member is not null)
                        {
                            var elementPath = parameter + "." + member.ElementName;
                            return new JsonBodyResult<T>(default!, global::Poly.Runtime.DomainFailure.Argument(
                                "'" + member.ElementName + "' is not valid for its expected type.", elementPath, null, domain + "." + elementPath + ".Argument"));
                        }
                        return new JsonBodyResult<T>(default!, global::Poly.Runtime.DomainFailure.Argument(
                            "The request body is not valid JSON for the expected type.", parameter, null, domain + "." + parameter + ".Argument"));
                    }
                }
                catch (global::System.Text.Json.JsonException)
                {
                    return new JsonBodyResult<T>(default!, global::Poly.Runtime.DomainFailure.Argument(
                        "The request body is not valid JSON for the expected type.", parameter, null, domain + "." + parameter + ".Argument"));
                }
            }

            private static bool HasJsonProperty(global::System.Text.Json.JsonElement root, string name)
            {
                foreach (var property in root.EnumerateObject())
                {
                    if (string.Equals(property.Name, name, global::System.StringComparison.OrdinalIgnoreCase)
                        && property.Value.ValueKind != global::System.Text.Json.JsonValueKind.Null)
                        return true;
                }
                return false;
            }

            private static BodyMember? FindBodyMember(global::System.Collections.Generic.IReadOnlyList<BodyMember> members, string name)
            {
                foreach (var member in members)
                {
                    if (string.Equals(member.JsonName, name, global::System.StringComparison.OrdinalIgnoreCase)
                        || string.Equals(member.ElementName, name, global::System.StringComparison.OrdinalIgnoreCase))
                        return member;
                }
                return null;
            }

            private static string? JsonErrorProperty(string? path)
            {
                if (string.IsNullOrEmpty(path) || !path!.StartsWith("$.", global::System.StringComparison.Ordinal))
                    return null;
                var rest = path.Substring(2);
                var end = rest.IndexOf('.');
                var bracket = rest.IndexOf('[');
                if (bracket >= 0 && (end < 0 || bracket < end))
                    end = bracket;
                return end < 0 ? rest : rest.Substring(0, end);
            }

            /// <summary>Localizes a domain failure for a culture (#1982); the Program installs the workspace's domains.</summary>
            public static global::System.Func<global::Poly.Runtime.DomainFailure, global::System.Globalization.CultureInfo, string>? Localize { get; set; }

            /// <summary>The localized title of a failure kind for a culture (#1982), or null.</summary>
            public static global::System.Func<string, string, string?>? Titles { get; set; }

            public static global::Microsoft.AspNetCore.Http.IResult FromDomainFailure(
                global::Poly.Runtime.DomainFailure failure, int? statusOverride = null, string? alias = null, string? messageTemplate = null)
            {
                var extensions = new global::System.Collections.Generic.Dictionary<string, object?> { ["code"] = failure.Code };
                if (alias is not null) extensions["alias"] = alias;
                if (failure.ElementPath is not null) extensions["elementPath"] = failure.ElementPath;
                if (failure.Guard is not null) extensions["guard"] = failure.Guard;
                var statusCode = global::Poly.Runtime.DomainFailureStatus.Http(failure.Kind, statusOverride);
                if (statusOverride is null && failure.Kind == global::Poly.Runtime.DomainFailureKind.MissingTarget)
                    statusCode = 404;
                var title = statusCode == 404 && failure.Kind == global::Poly.Runtime.DomainFailureKind.MissingTarget
                    ? "Not Found"
                    : failure.Kind.ToString();
                return new global::Poly.Generated.Host.FailureProblem(failure, statusCode, title, extensions, messageTemplate, Localize, Titles);
            }

            public static global::Microsoft.AspNetCore.Http.IResult Status(
                int status, string title, string? detail = null, string? code = null, string? alias = null)
            {
                if (code is not null || alias is not null)
                {
                    var extensions = new global::System.Collections.Generic.Dictionary<string, object?>();
                    if (code is not null) extensions["code"] = code;
                    if (alias is not null) extensions["alias"] = alias;
                    return global::Microsoft.AspNetCore.Http.Results.Problem(
                        detail: detail, statusCode: status, title: title, extensions: extensions);
                }
                return global::Microsoft.AspNetCore.Http.Results.Problem(detail: detail, statusCode: status, title: title);
            }
        }
        """;

    private static IReadOnlyList<(string JsonName, string ElementName, bool Required)> BodyMembers(
        Domain domain, string typeName) {
        Poly.DomainModeling.Ontology.ValueType? valueType = domain.Types.OfType<Poly.DomainModeling.Ontology.ValueType>()
            .FirstOrDefault(type => string.Equals(type.Name, typeName, StringComparison.Ordinal));
        if (valueType is null) {
            foreach (var contract in domain.ImportedContracts) {
                valueType = contract.Types.FirstOrDefault(type =>
                    string.Equals(type.Name, typeName, StringComparison.Ordinal));
                if (valueType is not null)
                    break;
                var key = contract.EntityKeys.FirstOrDefault(candidate =>
                    string.Equals(candidate.ReferenceTypeName, typeName, StringComparison.Ordinal));
                if (key is not null) {
                    valueType = key.ToReferenceValueType();
                    break;
                }
            }
        }
        if (valueType is null)
            return [];
        return [.. valueType.Properties.Select(property => (
            JsonName: System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(
                DomainTypeMapping.ToPascalCase(property.Name)),
            ElementName: property.Name,
            Required: !property.Constraints.OfType<OptionalConstraint>().Any()))];
    }

    private static SeedRecord? FindSeedRecord(DomainSeed seed, string entity, IReadOnlyList<object> keyValues) {
        foreach (var record in seed.Records) {
            if (!string.Equals(record.Entity, entity, StringComparison.Ordinal))
                continue;
            if (record.NaturalKey.Count != keyValues.Count)
                continue;
            var matches = true;
            for (var index = 0; index < keyValues.Count; index++) {
                var field = record.Fields.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, record.NaturalKey[index], StringComparison.Ordinal));
                if (field is null
                    || field.Value.Kind != SeedValueKind.Literal
                    || !Equals(field.Value.Literal, keyValues[index])) {
                    matches = false;
                    break;
                }
            }
            if (matches)
                return record;
        }
        return null;
    }

    private static IReadOnlyList<(int Index, SeedRecord Record)> OrderSeedRecords(DomainSeed seed) {
        var indices = Enumerable.Range(0, seed.Records.Count).ToList();
        var recordIndex = new Dictionary<SeedRecord, int>();
        for (var index = 0; index < seed.Records.Count; index++)
            recordIndex[seed.Records[index]] = index;
        var dependencies = new Dictionary<int, List<int>>();
        for (var index = 0; index < seed.Records.Count; index++) {
            var record = seed.Records[index];
            var deps = new List<int>();
            foreach (var field in record.Fields) {
                if (field.Value.Kind != SeedValueKind.Reference)
                    continue;
                var target = FindSeedRecord(seed, field.Value.ReferenceEntity ?? "", field.Value.ReferenceKey ?? []);
                if (target is null)
                    continue;
                if (recordIndex.TryGetValue(target, out var targetIndex)
                    && targetIndex != index && !deps.Contains(targetIndex))
                    deps.Add(targetIndex);
            }
            dependencies[index] = deps;
        }
        var ordered = new List<int>();
        var state = new Dictionary<int, int>();
        void Visit(int index) {
            if (state.TryGetValue(index, out var mark)) {
                if (mark == 1)
                    throw new InvalidOperationException($"Seed '{seed.Name}' has a cyclic record reference.");
                return;
            }
            state[index] = 1;
            foreach (var dependency in dependencies[index])
                Visit(dependency);
            state[index] = 2;
            ordered.Add(index);
        }
        foreach (var index in indices)
            Visit(index);
        return ordered.Select(index => (index, seed.Records[index])).ToList();
    }

    private static string SeedLiteralExpression(Domain domain, string typeName, object? literal) {
        if (domain.Types.OfType<EnumType>().FirstOrDefault(type =>
            string.Equals(type.Name, typeName, StringComparison.Ordinal)) is { } enumType) {
            var member = literal as string ?? "";
            return $"global::{CSharpEmit.CSharpNamespace(domain)}.{Escape(enumType.Name)}.{Escape(member)}";
        }
        return typeName switch {
            "Text" or "String" => $"\"{EscapeViewString(literal as string ?? "")}\"",
            "Boolean" or "Bool" => literal is true ? "true" : "false",
            "Number" or "Int64" => Poly.DomainModeling.Ontology.NumberText.Format(literal) + "L",
            "Int" or "Int32" => Poly.DomainModeling.Ontology.NumberText.Format(literal),
            "Decimal" => Poly.DomainModeling.Ontology.NumberText.Format(literal) + "m",
            "Float" or "Double" => Poly.DomainModeling.Ontology.NumberText.Format(literal) + "d",
            "Float32" => Poly.DomainModeling.Ontology.NumberText.Format(literal) + "f",
            "Uuid" or "Guid" => $"global::System.Guid.Parse(\"{(literal as string ?? "")}\")",
            _ => throw new InvalidOperationException(
                $"Seed value type '{typeName}' is not supported by the seed emitter."),
        };
    }

    private static string EmitDomainSeeding(DomainEntry entry) {
        var domain = entry.Domain;
        var ns = CSharpEmit.CSharpNamespace(domain);
        var entities = domain.Types.OfType<Entity>().ToDictionary(entity => entity.Name, StringComparer.Ordinal);
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Linq;");
        sb.AppendLine("using Microsoft.EntityFrameworkCore;");
        sb.AppendLine();
        sb.AppendLine($"namespace {ns};");
        sb.AppendLine();
        sb.AppendLine($"public static class {Escape(domain.Name)}Seeding");
        sb.AppendLine("{");
        sb.AppendLine($"    public static async global::System.Threading.Tasks.Task SeedAsync(");
        sb.AppendLine($"        global::{ns}.{Escape(domain.Name)}DbContext db,");
        sb.AppendLine("        global::System.Threading.CancellationToken ct = default)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(db);");
        foreach (var seed in domain.Seeds) {
            var ordered = OrderSeedRecords(seed);
            var allReferences = new HashSet<SeedRecord>();
            foreach (var record in seed.Records) {
                foreach (var field in record.Fields) {
                    if (field.Value.Kind != SeedValueKind.Reference)
                        continue;
                    var target = FindSeedRecord(seed, field.Value.ReferenceEntity ?? "", field.Value.ReferenceKey ?? []);
                    if (target is not null)
                        allReferences.Add(target);
                }
            }
            var recordIndex = new Dictionary<SeedRecord, int>();
            for (var index = 0; index < seed.Records.Count; index++)
                recordIndex[seed.Records[index]] = index;
            foreach (var (index, record) in ordered) {
                var entity = entities[record.Entity];
                var structure = entry.Analysis!.GetStructure(entity)
                    ?? throw new InvalidOperationException($"Seed '{seed.Name}' entity '{record.Entity}' has no structure facts.");
                var slots = structure.CreateSlots
                    .Where(slot => slot.Kind is not (CreateSlotKind.Generated or CreateSlotKind.ActionInitialized))
                    .ToList();
                var valuesByName = record.Fields.ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
                var predicates = new List<string>();
                foreach (var keyField in record.NaturalKey) {
                    var property = entity.Properties.First(item => string.Equals(item.Name, keyField, StringComparison.Ordinal));
                    var keyValue = valuesByName[keyField].Literal;
                    predicates.Add(
                        $"row.{Escape(DomainTypeMapping.ToPascalCase(keyField))} == {SeedLiteralExpression(domain, property.Type.TypeName, keyValue)}");
                }
                var variable = $"seedRecord{index}";
                var referenced = allReferences.Contains(record);
                if (referenced) {
                    sb.AppendLine($"        global::{ns}.{Escape(record.Entity)} {variable};");
                }
                sb.AppendLine("        {");
                sb.AppendLine(
                    $"            var existing = await db.Set<global::{ns}.{Escape(record.Entity)}>().FirstOrDefaultAsync(row => {string.Join(" && ", predicates)}, ct).ConfigureAwait(false);");
                if (referenced) {
                    sb.AppendLine($"            if (existing is not null) {variable} = existing;");
                    sb.AppendLine("            else {");
                }
                else {
                    sb.AppendLine("            if (existing is null) {");
                }
                var callArguments = new List<string>();
                foreach (var slot in slots) {
                    if (!valuesByName.TryGetValue(slot.Name, out var fieldValue))
                        continue;
                    string expression;
                    if (slot.Shape == CreateSlotShape.Reference) {
                        var target = FindSeedRecord(seed, fieldValue.ReferenceEntity ?? "", fieldValue.ReferenceKey ?? [])
                            ?? throw new InvalidOperationException(
                                $"Seed '{seed.Name}' record '{record.Entity}' field '{slot.Name}' references no seeded record.");
                        expression = $"seedRecord{recordIndex[target]}";
                    }
                    else {
                        expression = SeedLiteralExpression(domain, slot.Type.TypeName, fieldValue.Literal);
                    }
                    callArguments.Add($"{Escape(DomainTypeMapping.ToCamelCase(slot.Name))}: {expression}");
                }
                var call = $"global::{ns}.{Escape(record.Entity)}.Create({string.Join(", ", callArguments)})";
                const string indent = "                ";
                sb.AppendLine($"{indent}var created = {call};");
                sb.AppendLine($"{indent}if (!created.IsSuccess)");
                sb.AppendLine($"{indent}    throw new InvalidOperationException(\"Seed '{EscapeViewString(seed.Name)}' record '{EscapeViewString(record.Entity)}' failed: \" + (created.Error?.Code ?? \"unknown\") + \" \" + (created.Error?.Message ?? \"\"));");
                if (referenced) {
                    sb.AppendLine($"{indent}{variable} = created.Value;");
                    sb.AppendLine($"{indent}db.Set<global::{ns}.{Escape(record.Entity)}>().Add({variable});");
                }
                else {
                    sb.AppendLine($"{indent}db.Set<global::{ns}.{Escape(record.Entity)}>().Add(created.Value);");
                }
                sb.AppendLine($"{indent}await db.SaveChangesAsync(ct).ConfigureAwait(false);");
                sb.AppendLine("            }");
                sb.AppendLine("        }");
            }
        }
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string EmitCompositionSchema(
        IReadOnlyList<CompositionProducer> producers,
        IReadOnlySet<string> seedDomains) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Linq;");
        sb.AppendLine("using System.Threading;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine("using Microsoft.EntityFrameworkCore;");
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine("using Microsoft.Extensions.Hosting;");
        sb.AppendLine();
        sb.AppendLine("namespace Poly.Generated.Host;");
        sb.AppendLine();
        sb.AppendLine("public sealed class CompositionSchemaService : IHostedService");
        sb.AppendLine("{");
        sb.AppendLine("    private readonly IServiceProvider _services;");
        sb.AppendLine();
        sb.AppendLine("    public CompositionSchemaService(IServiceProvider services) => _services = services;");
        sb.AppendLine();
        sb.AppendLine("    public async Task StartAsync(CancellationToken cancellationToken)");
        sb.AppendLine("    {");
        sb.AppendLine("        using var scope = _services.CreateScope();");
        sb.AppendLine("        var sp = scope.ServiceProvider;");
        for (var seedIndex = 0; seedIndex < producers.Count; seedIndex++) {
            var producer = producers[seedIndex];
            var domain = producer.Entry.Domain;
            var vendor = CommitBoundaryFacts(domain);
            var checksSchemaId = seedDomains.Contains(domain.Name);
            sb.AppendLine(
                $"        await using var db{seedIndex} = await sp.GetRequiredService<IDbContextFactory<{producer.DbContextType}>>().CreateDbContextAsync(cancellationToken).ConfigureAwait(false);");
            if (vendor == "sqlite") {
                var schemaId = MinimalApiGenerator.SchemaId(domain, producer.Entry.Analysis!)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
                sb.AppendLine($"        var creator{seedIndex} = global::Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<global::Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>(db{seedIndex}.Database);");
                sb.AppendLine($"        var created{seedIndex} = !await creator{seedIndex}.ExistsAsync(cancellationToken).ConfigureAwait(false);");
                if (checksSchemaId)
                    sb.AppendLine($"        var complete{seedIndex} = true;");
                sb.AppendLine($"        if (created{seedIndex})");
                sb.AppendLine("        {");
                sb.AppendLine($"            await creator{seedIndex}.CreateAsync(cancellationToken).ConfigureAwait(false);");
                sb.AppendLine($"            await creator{seedIndex}.CreateTablesAsync(cancellationToken).ConfigureAwait(false);");
                sb.AppendLine("        }");
                sb.AppendLine("        else");
                sb.AppendLine("        {");
                sb.AppendLine($"            var tables{seedIndex} = db{seedIndex}.Model.GetEntityTypes().Select(entityType => entityType.GetTableName()).Where(name => name != null).Select(name => name!).Distinct().ToList();");
                sb.AppendLine($"            var existing{seedIndex} = await db{seedIndex}.Database.SqlQueryRaw<string>(\"SELECT name AS Value FROM sqlite_master WHERE type = 'table'\").ToListAsync(cancellationToken).ConfigureAwait(false);");
                sb.AppendLine($"            var missing{seedIndex} = tables{seedIndex}.Where(table => !existing{seedIndex}.Contains(table, StringComparer.OrdinalIgnoreCase)).ToList();");
                sb.AppendLine($"            if (missing{seedIndex}.Count == tables{seedIndex}.Count)");
                sb.AppendLine("            {");
                sb.AppendLine($"                await creator{seedIndex}.CreateTablesAsync(cancellationToken).ConfigureAwait(false);");
                sb.AppendLine($"                created{seedIndex} = true;");
                sb.AppendLine("            }");
                sb.AppendLine($"            else if (missing{seedIndex}.Count > 0)");
                sb.AppendLine("            {");
                if (checksSchemaId)
                    sb.AppendLine($"                complete{seedIndex} = false;");
                else
                    sb.AppendLine($"                throw new InvalidOperationException(\"The database for domain '{EscapeViewString(domain.Name)}' is incomplete (missing tables: \" + string.Join(\", \", missing{seedIndex}) + \"); delete it or run from another directory.\");");
                sb.AppendLine("            }");
                sb.AppendLine("        }");
                if (checksSchemaId) {
                    sb.AppendLine($"        if (created{seedIndex})");
                    sb.AppendLine("        {");
                    sb.AppendLine($"            await db{seedIndex}.Database.ExecuteSqlRawAsync(\"PRAGMA user_version = {schemaId}\", cancellationToken).ConfigureAwait(false);");
                    sb.AppendLine("        }");
                    sb.AppendLine("        else");
                    sb.AppendLine("        {");
                    sb.AppendLine($"            var found{seedIndex} = (await db{seedIndex}.Database.SqlQueryRaw<int>(\"SELECT user_version AS Value FROM pragma_user_version\").ToListAsync(cancellationToken).ConfigureAwait(false)).Single();");
                    sb.AppendLine($"            if (found{seedIndex} == 0)");
                    sb.AppendLine($"                throw new InvalidOperationException(\"The database for seed domain '{EscapeViewString(domain.Name)}' has tables but no schema id; delete it or run from another directory.\");");
                    sb.AppendLine($"            if (found{seedIndex} != {schemaId})");
                    sb.AppendLine($"                throw new InvalidOperationException(\"The database for seed domain '{EscapeViewString(domain.Name)}' was created by a different version of the model (schema id \" + found{seedIndex} + \", expected {schemaId}).\");");
                    sb.AppendLine($"            if (!complete{seedIndex})");
                    sb.AppendLine($"                throw new InvalidOperationException(\"The database for seed domain '{EscapeViewString(domain.Name)}' is incomplete; delete it or run from another directory.\");");
                    sb.AppendLine("        }");
                }
                else {
                    sb.AppendLine($"        if (created{seedIndex})");
                    sb.AppendLine("        {");
                    sb.AppendLine($"            var version{seedIndex} = (await db{seedIndex}.Database.SqlQueryRaw<int>(\"SELECT user_version AS Value FROM pragma_user_version\").ToListAsync(cancellationToken).ConfigureAwait(false)).Single();");
                    sb.AppendLine($"            if (version{seedIndex} == 0)");
                    sb.AppendLine($"                await db{seedIndex}.Database.ExecuteSqlRawAsync(\"PRAGMA user_version = {schemaId}\", cancellationToken).ConfigureAwait(false);");
                    sb.AppendLine("        }");
                }
            }
            else {
                sb.AppendLine($"        await db{seedIndex}.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);");
            }
        }
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string CommitBoundaryFacts(Domain domain) {
        var session = RuntimeAnalysisCache.Session(domain);
        var catalog = session.Options.Catalog;
        foreach (var id in session.Extensions.Concat(domain.Extensions).Distinct(StringComparer.Ordinal)) {
            var library = catalog.TryResolve(id) switch {
                Poly.DomainModeling.Compile.LibraryLookup lookup => lookup.Library,
                _ => null,
            };
            if (library is Poly.DomainModeling.Compile.IStoreVendorLibrary vendor)
                return vendor.StoreVendorId;
        }
        return "";
    }

    private static string EmitCompositionSeeding(IReadOnlyList<DomainEntry> seedDomains) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Threading;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine("using Microsoft.EntityFrameworkCore;");
        sb.AppendLine("using Microsoft.EntityFrameworkCore.Storage;");
        sb.AppendLine("using Microsoft.Extensions.Configuration;");
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine("using Microsoft.Extensions.Hosting;");
        sb.AppendLine("using Poly.Runtime;");
        sb.AppendLine();
        sb.AppendLine("namespace Poly.Generated.Host;");
        sb.AppendLine();
        sb.AppendLine("public static class CompositionSeeding");
        sb.AppendLine("{");
        sb.AppendLine("    public static async Task SeedAsync(IServiceProvider services, CancellationToken ct = default)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(services);");
        sb.AppendLine("        using var scope = services.CreateScope();");
        sb.AppendLine("        var sp = scope.ServiceProvider;");
        for (var seedIndex = 0; seedIndex < seedDomains.Count; seedIndex++) {
            var seedDomain = seedDomains[seedIndex];
            var ns = CSharpEmit.CSharpNamespace(seedDomain.Domain);
            var producer = ProducerFromEntry(seedDomain);
            sb.AppendLine(
                $"        await using var seedDb{seedIndex} = await sp.GetRequiredService<IDbContextFactory<{producer.DbContextType}>>().CreateDbContextAsync(ct).ConfigureAwait(false);");
            sb.AppendLine($"        await using var seedTransaction{seedIndex} = await seedDb{seedIndex}.Database.BeginTransactionAsync(ct).ConfigureAwait(false);");
            sb.AppendLine($"        using var seedScope{seedIndex} = WorkspaceTransactionScope.Enter(seedTransaction{seedIndex}.GetDbTransaction());");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine($"            await global::{ns}.{Escape(seedDomain.Domain.Name)}Seeding.SeedAsync(seedDb{seedIndex}, ct).ConfigureAwait(false);");
            sb.AppendLine($"            await seedTransaction{seedIndex}.CommitAsync(ct).ConfigureAwait(false);");
            sb.AppendLine("        }");
            sb.AppendLine("        catch");
            sb.AppendLine("        {");
            sb.AppendLine($"            await PolyRuntimeStorage.RollbackQuietlyAsync(seedTransaction{seedIndex}).ConfigureAwait(false);");
            sb.AppendLine("            throw;");
            sb.AppendLine("        }");
        }
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("public sealed class CompositionSeedingService : IHostedService");
        sb.AppendLine("{");
        sb.AppendLine("    private readonly IServiceProvider _services;");
        sb.AppendLine("    private readonly bool _enabled;");
        sb.AppendLine();
        sb.AppendLine("    public CompositionSeedingService(IServiceProvider services, IConfiguration configuration)");
        sb.AppendLine("    {");
        sb.AppendLine("        _services = services;");
        sb.AppendLine("        _enabled = !string.Equals(configuration[\"Poly:Seeding:Enabled\"], \"false\", StringComparison.OrdinalIgnoreCase);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public Task StartAsync(CancellationToken cancellationToken) =>");
        sb.AppendLine("        _enabled ? CompositionSeeding.SeedAsync(_services, cancellationToken) : Task.CompletedTask;");
        sb.AppendLine();
        sb.AppendLine("    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string EmitHub(
        DomainEntry domain,
        DomainHub hub,
        string hubClassName,
        SurfaceIndex surfaceIndex) {
        var usesActor = HubAuthorizationFacts.UsesActor(hub);
        var hasMethodRequires = hub.Subscriptions.Any(subscription => subscription.Requires.Count > 0)
            || hub.Presence is { Requires.Count: > 0 };
        var needsAuthorization = usesActor && hasMethodRequires;
        var needsPrincipalMapper = usesActor && hub.Presence is not null;
        var needsFailureHelper = usesActor && (needsAuthorization || hub.Presence is not null);

        string PolicyName(QualifiedPolicyReference reference) => HubAuthorizationFacts.PolicyName(domain.Domain, reference);
        string FailureCode(string elementPath, QualifiedPolicyReference reference) =>
            HubAuthorizationFacts.FailureCode(domain.Domain, elementPath, reference);

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using Microsoft.AspNetCore.SignalR;");
        if (needsAuthorization)
            sb.AppendLine("using Microsoft.AspNetCore.Authorization;");
        sb.AppendLine();
        sb.AppendLine("namespace Poly.Generated.Host;");
        sb.AppendLine();
        sb.AppendLine($"public static class {hubClassName}Groups");
        sb.AppendLine("{");
        foreach (var group in hub.Groups) {
            var keyType = CompositionTypeText(domain.Domain, group.KeyType.TypeName, surfaceIndex);
            sb.AppendLine($"    public static string {Escape(DomainTypeMapping.ToPascalCase(group.Name))}({keyType} {Escape(group.KeyField)}) =>");
            sb.AppendLine($"        \"{EscapeViewString(hub.Name)}:{EscapeViewString(group.Name)}:\" + global::System.Convert.ToString({Escape(group.KeyField)}, global::System.Globalization.CultureInfo.InvariantCulture);");
        }
        sb.AppendLine("}");
        sb.AppendLine();

        var presence = hub.Presence;
        var presenceType = presence is null
            ? null
            : $"global::{CSharpEmit.CSharpNamespace(domain.Domain)}.{Escape(presence.Name)}";
        sb.AppendLine($"public sealed class {hubClassName} : global::Microsoft.AspNetCore.SignalR.Hub");
        sb.AppendLine("{");
        if (presence is not null) {
            sb.AppendLine($"    private readonly {hubClassName}PresenceState _presence;");
            sb.AppendLine();
        }
        if (needsPrincipalMapper)
            sb.AppendLine("    private readonly global::Poly.Generated.Host.IPrincipalMapper _principalMapper;");
        if (needsAuthorization)
            sb.AppendLine("    private readonly global::Microsoft.AspNetCore.Authorization.IAuthorizationService _authorization;");
        if (presence is not null || needsPrincipalMapper || needsAuthorization)
            sb.AppendLine();
        if (presence is not null || needsPrincipalMapper || needsAuthorization) {
            var constructorParameters = new List<string>();
            if (presence is not null)
                constructorParameters.Add($"{hubClassName}PresenceState presence");
            if (needsPrincipalMapper)
                constructorParameters.Add("global::Poly.Generated.Host.IPrincipalMapper principalMapper");
            if (needsAuthorization)
                constructorParameters.Add("global::Microsoft.AspNetCore.Authorization.IAuthorizationService authorization");
            sb.AppendLine($"    public {hubClassName}({string.Join(", ", constructorParameters)})");
            sb.AppendLine("    {");
            if (presence is not null) {
                sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(presence);");
                sb.AppendLine("        _presence = presence;");
            }
            if (needsPrincipalMapper) {
                sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(principalMapper);");
                sb.AppendLine("        _principalMapper = principalMapper;");
            }
            if (needsAuthorization) {
                sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(authorization);");
                sb.AppendLine("        _authorization = authorization;");
            }
            sb.AppendLine("    }");
            sb.AppendLine();
        }
        if (needsFailureHelper) {
            sb.AppendLine("    private static global::Microsoft.AspNetCore.SignalR.HubException Failure(");
            sb.AppendLine("        global::Poly.Runtime.DomainFailureKind kind,");
            sb.AppendLine("        string code) =>");
            // #1971 / #1982: a structured error, the code its own field, so a client never parses wording.
            sb.AppendLine("        new global::Microsoft.AspNetCore.SignalR.HubException(");
            sb.AppendLine("            \"{\\\"status\\\":\" + global::Poly.Runtime.DomainFailureStatus.Http(kind)");
            sb.AppendLine("            + \",\\\"kind\\\":\" + global::System.Text.Json.JsonSerializer.Serialize(kind.ToString())");
            sb.AppendLine("            + \",\\\"code\\\":\" + global::System.Text.Json.JsonSerializer.Serialize(code) + \"}\");");
            sb.AppendLine();
        }
        if (needsAuthorization) {
            sb.AppendLine("    private async global::System.Threading.Tasks.Task AuthorizeAsync(string policyName, string failureCode)");
            sb.AppendLine("    {");
            sb.AppendLine("        var user = this.Context.User;");
            sb.AppendLine("        if (user is null || user.Identity?.IsAuthenticated != true)");
            sb.AppendLine("            throw Failure(global::Poly.Runtime.DomainFailureKind.Unauthenticated, failureCode);");
            sb.AppendLine("        var result = await _authorization.AuthorizeAsync(user, policyName).ConfigureAwait(false);");
            sb.AppendLine("        if (result.Succeeded)");
            sb.AppendLine("            return;");
            sb.AppendLine("        var unauthenticated = false;");
            sb.AppendLine("        if (result.Failure is { } failure)");
            sb.AppendLine("        {");
            sb.AppendLine("            foreach (var reason in failure.FailureReasons)");
            sb.AppendLine("            {");
            sb.AppendLine("                if (reason.Message.EndsWith(\".Unauthenticated\", global::System.StringComparison.Ordinal))");
            sb.AppendLine("                {");
            sb.AppendLine("                    unauthenticated = true;");
            sb.AppendLine("                    break;");
            sb.AppendLine("                }");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine("        throw Failure(unauthenticated ? global::Poly.Runtime.DomainFailureKind.Unauthenticated : global::Poly.Runtime.DomainFailureKind.Forbidden, failureCode);");
            sb.AppendLine("    }");
            sb.AppendLine();
        }
        foreach (var subscription in hub.Subscriptions) {
            var parameters = string.Join(", ", subscription.Parameters.Select(field =>
                $"{CompositionTypeText(domain.Domain, field.Type.TypeName, surfaceIndex)} {Escape(field.Name)}"));
            var keyField = subscription.Parameters.FirstOrDefault(field =>
                string.Equals(field.Name, subscription.KeyField, StringComparison.Ordinal));
            if (keyField is null)
                throw new InvalidOperationException($"Hub '{hub.Name}' subscription '{subscription.Name}' has no key field '{subscription.KeyField}'.");
            var groupCall = $"{hubClassName}Groups.{Escape(DomainTypeMapping.ToPascalCase(subscription.GroupName))}({Escape(keyField.Name)})";
            if (subscription.Requires.Count == 0) {
                sb.AppendLine($"    public global::System.Threading.Tasks.Task {Escape(subscription.Name)}({parameters}) =>");
                sb.AppendLine(subscription.Subscribe
                    ? $"        this.Groups.AddToGroupAsync(this.Context.ConnectionId, {groupCall});"
                    : $"        this.Groups.RemoveFromGroupAsync(this.Context.ConnectionId, {groupCall});");
            }
            else {
                sb.AppendLine($"    public async global::System.Threading.Tasks.Task {Escape(subscription.Name)}({parameters})");
                sb.AppendLine("    {");
                foreach (var reference in subscription.Requires) {
                    var code = FailureCode($"{hub.Name}.{subscription.Name}", reference);
                    sb.AppendLine($"        await AuthorizeAsync(\"{EscapeViewString(PolicyName(reference))}\", \"{EscapeViewString(code)}\").ConfigureAwait(false);");
                }
                sb.AppendLine(subscription.Subscribe
                    ? $"        await this.Groups.AddToGroupAsync(this.Context.ConnectionId, {groupCall}).ConfigureAwait(false);"
                    : $"        await this.Groups.RemoveFromGroupAsync(this.Context.ConnectionId, {groupCall}).ConfigureAwait(false);");
                sb.AppendLine("    }");
            }
            sb.AppendLine();
        }
        if (presence is not null) {
            var fields = presence.Fields;
            var keyField = fields.First(field => string.Equals(field.Name, presence.KeyField, StringComparison.Ordinal));
            var keyType = CompositionTypeText(domain.Domain, keyField.Type.TypeName, surfaceIndex);
            var keyName = Escape(keyField.Name);
            var groupCall = $"{hubClassName}Groups.{Escape(DomainTypeMapping.ToPascalCase(presence.GroupName))}({keyName})";
            IReadOnlyList<(HubField Field, string Type, string Name)> FieldVariables(IEnumerable<HubField> selected) =>
                [.. selected.Select(field => (
                    field,
                    CompositionTypeText(domain.Domain, field.Type.TypeName, surfaceIndex),
                    Escape(field.Name)))];
            var allFields = FieldVariables(fields);
            var joinFields = usesActor
                ? [.. allFields.Where(field => !string.Equals(field.Field.Name, "actorName", StringComparison.Ordinal))]
                : allFields;
            var joinParameters = string.Join(", ", joinFields.Select(field => $"{field.Type} {field.Name}"));
            var joinArgumentNames = new NameAllocator([.. allFields.Select(field => field.Name), "presence", "entries", "context", "connectionId"]);
            var actorNameVariable = joinArgumentNames.Unique("__actorName");
            var joinArguments = string.Join(", ", fields.Select(field =>
                usesActor && string.Equals(field.Name, "actorName", StringComparison.Ordinal)
                    ? actorNameVariable
                    : Escape(field.Name)));
            var presenceElementPath = $"{hub.Name}.{presence.Name}";
            var presenceDenyCode = presence.Requires.Count > 0
                ? FailureCode(presenceElementPath, presence.Requires[0])
                : HubAuthorizationFacts.ConnectUnauthenticatedCode(domain.Domain, hub);
            sb.AppendLine($"    public async global::System.Threading.Tasks.Task Join({joinParameters})");
            sb.AppendLine("    {");
            foreach (var reference in presence.Requires) {
                sb.AppendLine($"        await AuthorizeAsync(\"{EscapeViewString(PolicyName(reference))}\", \"{EscapeViewString(FailureCode(presenceElementPath, reference))}\").ConfigureAwait(false);");
            }
            if (usesActor) {
                var userVariable = joinArgumentNames.Unique("actorUser");
                sb.AppendLine($"        var {userVariable} = this.Context.User;");
                sb.AppendLine($"        var {actorNameVariable} = {userVariable} is null ? null : _principalMapper.Map({userVariable})?.Id;");
                sb.AppendLine($"        if ({actorNameVariable} is null)");
                sb.AppendLine($"            throw Failure(global::Poly.Runtime.DomainFailureKind.Unauthenticated, \"{EscapeViewString(presenceDenyCode)}\");");
            }
            sb.AppendLine($"        var entries = _presence.Join({groupCall}, this.Context.ConnectionId, {joinArguments});");
            sb.AppendLine($"        await this.Groups.AddToGroupAsync(this.Context.ConnectionId, {groupCall}).ConfigureAwait(false);");
            sb.AppendLine($"        await this.Clients.Group({groupCall}).SendAsync(\"Presence\", {keyName}, entries).ConfigureAwait(false);");
            sb.AppendLine("    }");
            sb.AppendLine();
            var proposing = fields.First(field => string.Equals(field.Name, "proposing", StringComparison.Ordinal));
            var proposingType = CompositionTypeText(domain.Domain, proposing.Type.TypeName, surfaceIndex);
            void AppendPresenceAuthorization() {
                foreach (var reference in presence.Requires) {
                    sb.AppendLine($"        await AuthorizeAsync(\"{EscapeViewString(PolicyName(reference))}\", \"{EscapeViewString(FailureCode(presenceElementPath, reference))}\").ConfigureAwait(false);");
                }
            }
            if (presence.Requires.Count == 0) {
                sb.AppendLine($"    public async global::System.Threading.Tasks.Task SetProposing({keyType} {keyName}, {proposingType} {Escape(proposing.Name)})");
                sb.AppendLine("    {");
            }
            else {
                sb.AppendLine($"    public async global::System.Threading.Tasks.Task SetProposing({keyType} {keyName}, {proposingType} {Escape(proposing.Name)})");
                sb.AppendLine("    {");
                AppendPresenceAuthorization();
            }
            sb.AppendLine($"        var entries = _presence.SetProposing({groupCall}, this.Context.ConnectionId, {keyName}, {Escape(proposing.Name)});");
            sb.AppendLine($"        await this.Clients.Group({groupCall}).SendAsync(\"Presence\", {keyName}, entries).ConfigureAwait(false);");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine($"    public async global::System.Threading.Tasks.Task Leave({keyType} {keyName})");
            sb.AppendLine("    {");
            AppendPresenceAuthorization();
            sb.AppendLine($"        var entries = _presence.Leave({groupCall}, this.Context.ConnectionId, {keyName});");
            sb.AppendLine($"        await this.Groups.RemoveFromGroupAsync(this.Context.ConnectionId, {groupCall}).ConfigureAwait(false);");
            sb.AppendLine($"        await this.Clients.Group({groupCall}).SendAsync(\"Presence\", {keyName}, entries).ConfigureAwait(false);");
            sb.AppendLine("    }");
            sb.AppendLine();
            if (presence.Requires.Count == 0) {
                sb.AppendLine($"    public {presenceType}[] GetPresence({keyType} {keyName}) =>");
                sb.AppendLine($"        _presence.Who({groupCall});");
            }
            else {
                sb.AppendLine($"    public async global::System.Threading.Tasks.Task<{presenceType}[]> GetPresence({keyType} {keyName})");
                sb.AppendLine("    {");
                AppendPresenceAuthorization();
                sb.AppendLine($"        return _presence.Who({groupCall});");
                sb.AppendLine("    }");
            }
            sb.AppendLine();
            sb.AppendLine("    public override async global::System.Threading.Tasks.Task OnDisconnectedAsync(global::System.Exception? exception)");
            sb.AppendLine("    {");
            sb.AppendLine("        try");
            sb.AppendLine("        {");
            sb.AppendLine("            foreach (var departure in _presence.LeaveAll(this.Context.ConnectionId))");
            sb.AppendLine("            {");
            sb.AppendLine("                try");
            sb.AppendLine("                {");
            sb.AppendLine("                    await this.Clients.Group(departure.Group).SendAsync(\"Presence\", departure.Key, departure.Entries).ConfigureAwait(false);");
            sb.AppendLine("                }");
            sb.AppendLine("                catch (global::System.Exception)");
            sb.AppendLine("                {");
            sb.AppendLine("                    // Presence cleanup is best-effort; the connection may already be gone.");
            sb.AppendLine("                }");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine("        finally");
            sb.AppendLine("        {");
            sb.AppendLine("            await base.OnDisconnectedAsync(exception).ConfigureAwait(false);");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
        }
        sb.AppendLine("}");
        sb.AppendLine();

        if (presence is not null) {
            var fields = presence.Fields;
            var keyField = fields.First(field => string.Equals(field.Name, presence.KeyField, StringComparison.Ordinal));
            var keyType = CompositionTypeText(domain.Domain, keyField.Type.TypeName, surfaceIndex);
            var keyName = Escape(keyField.Name);
            sb.AppendLine($"public sealed class {hubClassName}PresenceState");
            sb.AppendLine("{");
            sb.AppendLine("    private readonly object _gate = new();");
            sb.AppendLine("    private readonly global::System.Collections.Generic.Dictionary<string, global::System.Collections.Generic.Dictionary<string, Entry>> _groups = new(global::System.StringComparer.Ordinal);");
            sb.AppendLine();
            var entryParameters = new List<string>();
            foreach (var field in fields) {
                var type = CompositionTypeText(domain.Domain, field.Type.TypeName, surfaceIndex);
                entryParameters.Add($"{type} {Escape(DomainTypeMapping.ToPascalCase(field.Name))}");
            }
            entryParameters.Add("string ConnectionId");
            sb.AppendLine($"    private sealed record Entry({string.Join(", ", entryParameters)});");
            sb.AppendLine();
            sb.AppendLine($"    public sealed record Departure(string Group, {keyType} Key, {presenceType}[] Entries);");
            sb.AppendLine();
            var joinParameters = string.Join(", ", fields.Select(field =>
                $"{CompositionTypeText(domain.Domain, field.Type.TypeName, surfaceIndex)} {Escape(field.Name)}"));
            var entryInit = string.Join(", ", fields.Select(field =>
                $"{Escape(DomainTypeMapping.ToPascalCase(field.Name))}: {Escape(field.Name)}").Append("ConnectionId: connectionId"));
            sb.AppendLine($"    public {presenceType}[] Join(string group, string connectionId, {joinParameters})");
            sb.AppendLine("    {");
            sb.AppendLine("        lock (_gate)");
            sb.AppendLine("        {");
            sb.AppendLine("            if (!_groups.TryGetValue(group, out var entries))");
            sb.AppendLine("                _groups[group] = entries = new global::System.Collections.Generic.Dictionary<string, Entry>(global::System.StringComparer.Ordinal);");
            sb.AppendLine($"            entries[connectionId] = new Entry({entryInit});");
            sb.AppendLine("            return Snapshot(entries);");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            var proposing = fields.First(field => string.Equals(field.Name, "proposing", StringComparison.Ordinal));
            sb.AppendLine($"    public {presenceType}[] SetProposing(string group, string connectionId, {keyType} {keyName}, bool proposing)");
            sb.AppendLine("    {");
            sb.AppendLine("        lock (_gate)");
            sb.AppendLine("        {");
            sb.AppendLine("            if (!_groups.TryGetValue(group, out var entries))");
            sb.AppendLine("                return [];");
            sb.AppendLine("            if (entries.TryGetValue(connectionId, out var existing))");
            sb.AppendLine($"                entries[connectionId] = existing with {{ {Escape(DomainTypeMapping.ToPascalCase(proposing.Name))} = proposing }};");
            sb.AppendLine("            return Snapshot(entries);");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine($"    public {presenceType}[] Leave(string group, string connectionId, {keyType} {keyName})");
            sb.AppendLine("    {");
            sb.AppendLine("        lock (_gate)");
            sb.AppendLine("        {");
            sb.AppendLine("            if (!_groups.TryGetValue(group, out var entries))");
            sb.AppendLine("                return [];");
            sb.AppendLine("            entries.Remove(connectionId);");
            sb.AppendLine("            if (entries.Count == 0)");
            sb.AppendLine("                _groups.Remove(group);");
            sb.AppendLine("            return Snapshot(entries);");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine($"    public {presenceType}[] Who(string group)");
            sb.AppendLine("    {");
            sb.AppendLine("        lock (_gate)");
            sb.AppendLine("            return _groups.TryGetValue(group, out var entries) ? Snapshot(entries) : [];");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    public Departure[] LeaveAll(string connectionId)");
            sb.AppendLine("    {");
            sb.AppendLine("        lock (_gate)");
            sb.AppendLine("        {");
            sb.AppendLine("            var result = new global::System.Collections.Generic.List<Departure>();");
            sb.AppendLine("            var empty = new global::System.Collections.Generic.List<string>();");
            sb.AppendLine("            foreach (var pair in _groups)");
            sb.AppendLine("            {");
            sb.AppendLine("                if (!pair.Value.TryGetValue(connectionId, out var removed))");
            sb.AppendLine("                    continue;");
            sb.AppendLine("                pair.Value.Remove(connectionId);");
            sb.AppendLine($"                result.Add(new Departure(pair.Key, removed.{Escape(DomainTypeMapping.ToPascalCase(keyField.Name))}, Snapshot(pair.Value)));");
            sb.AppendLine("                if (pair.Value.Count == 0)");
            sb.AppendLine("                    empty.Add(pair.Key);");
            sb.AppendLine("            }");
            sb.AppendLine("            foreach (var group in empty)");
            sb.AppendLine("                _groups.Remove(group);");
            sb.AppendLine("            return [.. result];");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            var snapshotArgs = string.Join(", ", fields.Select(field =>
                $"entry.{Escape(DomainTypeMapping.ToPascalCase(field.Name))}").Append("entry.ConnectionId"));
            sb.AppendLine($"    private static {presenceType}[] Snapshot(global::System.Collections.Generic.Dictionary<string, Entry> entries)");
            sb.AppendLine("    {");
            sb.AppendLine($"        var result = new global::System.Collections.Generic.List<{presenceType}>(entries.Count);");
            sb.AppendLine("        foreach (var entry in entries.Values)");
            sb.AppendLine($"            result.Add(new {presenceType}({snapshotArgs}));");
            sb.AppendLine("        return [.. result];");
            sb.AppendLine("    }");
            sb.AppendLine("}");
        }
        return sb.ToString();
    }

    private static void AppendHubNoticeCalls(
        StringBuilder sb,
        string indent,
        IReadOnlyList<(DomainEntry Domain, DomainHub Hub, string HubClass, HubNotice Notice)> notices,
        IReadOnlyDictionary<string, string> hubContextVariables,
        IReadOnlyDictionary<string, string> inputBindings,
        DomainView? responseView,
        string? resultExpression,
        string publishName) {
        foreach (var (_, hub, hubClass, notice) in notices) {
            var hubVariable = hubContextVariables[hubClass];
            var groupMethod = $"global::Poly.Generated.Host.{hubClass}Groups.{Escape(DomainTypeMapping.ToPascalCase(notice.GroupName))}";
            string ResolveField(string fieldName) {
                if (inputBindings.TryGetValue(fieldName, out var input))
                    return input;
                if (responseView is not null && resultExpression is not null) {
                    var viewField = responseView.Fields.FirstOrDefault(field =>
                        string.Equals(field.Name, fieldName, StringComparison.OrdinalIgnoreCase));
                    if (viewField is not null)
                        return $"{resultExpression}.{Escape(DomainTypeMapping.ToPascalCase(viewField.Name))}";
                }
                throw new InvalidOperationException(
                    $"Hub notice '{hub.Name}.{notice.Name}' field '{fieldName}' binds no action input or projected response-view field.");
            }
            var keyExpression = ResolveField(notice.KeyField);
            var arguments = notice.Fields.Select(field => ResolveField(field.Name)).ToList();
            sb.AppendLine(
                $"{indent}{publishName}({Escape(hubVariable)}, {groupMethod}({keyExpression}), \"{EscapeViewString(notice.Name)}\""
                + (arguments.Count > 0 ? ", " + string.Join(", ", arguments) : "")
                + ");");
        }
    }

    private sealed record ViewSourceProjectionNames(
        string ExpressionName,
        string ExtensionName,
        string? PartTypeName,
        IReadOnlyList<(ViewField Field, string PropertyName)> Properties);

    private sealed record DomainViewProjectionNames(
        string ProjectionsClass,
        IReadOnlyDictionary<(string View, string Source), ViewSourceProjectionNames> Sources);

    private static DomainViewProjectionNames BuildViewProjectionNames(DomainEntry domain) {
        var projectionsClass = Escape(domain.Domain.Name) + "Projections";
        var used = new HashSet<string>(
            domain.Domain.Views.Select(view => Escape(view.Name)), StringComparer.Ordinal);
        string Allocate(string preferred) {
            var candidate = preferred;
            for (var suffix = 2; !used.Add(candidate); suffix++)
                candidate = preferred + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return candidate;
        }
        var sources = new Dictionary<(string View, string Source), ViewSourceProjectionNames>();
        foreach (var view in domain.Domain.Views) {
            if (view.Sources.Count == 0)
                continue;
            var multiSource = view.Sources.Count > 1;
            foreach (var source in view.Sources) {
                string expressionName;
                string extensionName;
                string? partTypeName = null;
                if (!multiSource) {
                    expressionName = Escape(view.Name);
                    extensionName = "Select" + expressionName;
                }
                else {
                    expressionName = Allocate(
                        Escape(view.Name) + Escape(DomainTypeMapping.ToPascalCase(source.Name)));
                    extensionName = "Select" + expressionName;
                    partTypeName = Allocate(expressionName + "Part");
                }
                var properties = new List<(ViewField Field, string PropertyName)>();
                var propertyNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var field in view.Fields.Where(field =>
                             string.Equals(field.SourceName, source.Name, StringComparison.Ordinal))) {
                    var baseName = DomainTypeMapping.ToPascalCase(field.Name);
                    var propertyName = baseName;
                    for (var suffix = 2; !propertyNames.Add(propertyName); suffix++)
                        propertyName = baseName + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    properties.Add((field, propertyName));
                }
                sources[(view.Name, source.Name)] =
                    new ViewSourceProjectionNames(expressionName, extensionName, partTypeName, properties);
            }
        }
        return new DomainViewProjectionNames(projectionsClass, sources);
    }

    private static (ImportedContract Contract, string TypeName, bool IsOptional) ResolveViewFieldContract(
        Domain domain, ViewSource source, string fieldName) {
        foreach (var candidate in domain.ImportedContracts) {
            var surface = candidate.EntitySurfaces.FirstOrDefault(item =>
                string.Equals(item.Entity, source.Entity, StringComparison.Ordinal));
            var exportedField = surface?.Fields.FirstOrDefault(item =>
                string.Equals(item.Name, fieldName, StringComparison.Ordinal));
            if (exportedField is not null)
                return (candidate, exportedField.TypeName, exportedField.IsOptional);
            var key = candidate.EntityKeys.FirstOrDefault(item =>
                string.Equals(item.Entity, source.Entity, StringComparison.Ordinal));
            var keyField = key?.KeyFields.FirstOrDefault(item =>
                string.Equals(item.Name, fieldName, StringComparison.Ordinal));
            if (keyField is not null)
                return (candidate, keyField.TypeName, false);
        }
        throw new InvalidOperationException(
            $"View field '{source.Entity}.{fieldName}' cannot resolve on any imported contract.");
    }

    private static string ViewFieldClrType(Domain domain, ViewSource source, string fieldName, bool nonNullable = false) {
        var (contract, typeName, optional) = ResolveViewFieldContract(domain, source, fieldName);
        var head = ContractValueShape.IsBuiltInClrType(typeName)
            ? ContractValueShape.ClrTypeName(typeName)
            : $"global::Poly.Generated.{Escape(DomainTypeMapping.ToPascalCase(contract.SourceIdentifier))}.{Escape(ContractValueShape.ClrTypeName(typeName))}";
        return !nonNullable && optional ? head + "?" : head;
    }

    private static string EmitCompositionProjections(DomainEntry domain, IReadOnlyList<DomainEntry> domains) {
        var names = BuildViewProjectionNames(domain);
        var records = new List<string>();
        var fields = new List<string>();
        var extensions = new List<string>();
        foreach (var view in domain.Domain.Views) {
            if (view.Sources.Count == 0)
                continue;
            var dtoType = $"global::{CSharpEmit.CSharpNamespace(domain.Domain)}.{Escape(view.Name)}";
            var multiSource = view.Sources.Count > 1;
            foreach (var source in view.Sources) {
                var producer = ResolveViewProducer(domain, source, domains);
                var entityType = $"global::{producer.Namespace}.{Escape(source.Entity)}";
                var sourceNames = names.Sources[(view.Name, source.Name)];
                var keyProperty = Escape(DomainTypeMapping.ToPascalCase(source.KeyField));
                var resultType = multiSource
                    ? $"{names.ProjectionsClass}.{sourceNames.PartTypeName!}"
                    : dtoType;
                if (multiSource) {
                    var partTypeName = sourceNames.PartTypeName!;
                    if (sourceNames.Properties.Count == 0) {
                        var keyType = ViewFieldClrType(domain.Domain, source, source.KeyField, nonNullable: true);
                        records.Add($"    public sealed record {partTypeName}({keyType} Key);");
                        fields.Add(
                            $"    private static readonly Expression<Func<{entityType}, {resultType}>> To{sourceNames.ExpressionName}Expression =\n"
                            + $"        x => new {partTypeName}(x.{keyProperty});");
                    }
                    else {
                        var parameters = string.Join(", ", sourceNames.Properties.Select(item =>
                            $"{ViewFieldClrType(domain.Domain, source, item.Field.FieldName)} {Escape(item.PropertyName)}"));
                        records.Add($"    public sealed record {partTypeName}({parameters});");
                        var arguments = string.Join(", ", sourceNames.Properties.Select(item =>
                            $"x.{Escape(DomainTypeMapping.ToPascalCase(item.Field.FieldName))}"));
                        fields.Add(
                            $"    private static readonly Expression<Func<{entityType}, {resultType}>> To{sourceNames.ExpressionName}Expression =\n"
                            + $"        x => new {partTypeName}({arguments});");
                    }
                }
                else {
                    var arguments = string.Join(", ", view.Fields.Select(field =>
                        $"x.{Escape(DomainTypeMapping.ToPascalCase(field.FieldName))}"));
                    fields.Add(
                        $"    private static readonly Expression<Func<{entityType}, {resultType}>> To{sourceNames.ExpressionName}Expression =\n"
                        + $"        x => new {dtoType}({arguments});");
                }
                extensions.Add(
                    $"    extension({entityType})\n"
                    + "    {\n"
                    + $"        public static Expression<Func<{entityType}, {resultType}>> To{sourceNames.ExpressionName} => To{sourceNames.ExpressionName}Expression;\n"
                    + "    }");
                extensions.Add(
                    $"    extension(IQueryable<{entityType}> source)\n"
                    + "    {\n"
                    + $"        public IQueryable<{resultType}> {sourceNames.ExtensionName}() =>\n"
                    + $"            source.Select({entityType}.To{sourceNames.ExpressionName});\n"
                    + "    }");
            }
        }
        var builder = new StringBuilder();
        builder.Append("// <auto-generated/>\n");
        builder.Append("#nullable enable\n\n");
        builder.Append("using System;\n");
        builder.Append("using System.Linq;\n");
        builder.Append("using System.Linq.Expressions;\n\n");
        builder.Append("namespace Poly.Generated.Host;\n\n");
        builder.Append("/// <summary>\n");
        builder.Append("/// View DTO projection expressions and select extensions. View domain projects reference only the\n");
        builder.Append("/// contracts project, so they live in the generated Host next to the composition host.\n");
        builder.Append("/// </summary>\n");
        builder.Append("public static class ").Append(names.ProjectionsClass).Append(" {\n");
        if (records.Count > 0)
            builder.Append(string.Join("\n", records)).Append('\n');
        if (records.Count > 0 && fields.Count > 0)
            builder.Append('\n');
        builder.Append(string.Join("\n\n", fields)).Append('\n');
        if (fields.Count > 0 && extensions.Count > 0)
            builder.Append('\n');
        builder.Append(string.Join("\n\n", extensions)).Append('\n');
        builder.Append("}\n");
        return builder.ToString();
    }

    private static void AppendViewProjection(
        StringBuilder sb,
        DomainEntry domain,
        DomainView view,
        IReadOnlyList<CompositionViewSource> sources,
        DomainViewProjectionNames projectionNames,
        IReadOnlyDictionary<string, string> dbNames,
        NameAllocator names,
        string tokenName,
        string indent,
        string notFoundProblem,
        string? transactionName = null,
        string? transactionDbName = null,
        Action<StringBuilder, string, string?>? afterCommit = null) {
        var dtoType = $"global::{CSharpEmit.CSharpNamespace(domain.Domain)}.{Escape(view.Name)}";
        void EmitNotFound(string currentIndent) {
            if (transactionName is null) {
                sb.AppendLine($"{currentIndent}return {notFoundProblem};");
                return;
            }
            sb.AppendLine($"{currentIndent}{{");
            sb.AppendLine($"{currentIndent}    await global::Poly.Runtime.PolyRuntimeStorage.RollbackQuietlyAsync({Escape(transactionName)}).ConfigureAwait(false);");
            sb.AppendLine($"{currentIndent}    {Escape(transactionDbName!)}.ChangeTracker.Clear();");
            sb.AppendLine($"{currentIndent}    return {notFoundProblem};");
            sb.AppendLine($"{currentIndent}}}");
        }
        if (sources.Count == 1) {
            var source = sources[0];
            var sourceNames = projectionNames.Sources[(view.Name, source.Source.Name)];
            var dbName = dbNames[source.Producer.Entry.Domain.Name];
            var rowName = names.Unique("row");
            var alias = names.Unique("x");
            sb.AppendLine(
                $"{indent}var {Escape(rowName)} = await {Escape(dbName)}.Set<{source.EntityType}>().AsNoTracking()"
                + $".Where({Escape(alias)} => {Escape(alias)}.{source.KeyProperty} == {Escape(source.ParameterName)})"
                + $".{sourceNames.ExtensionName}()"
                + $".SingleOrDefaultAsync({Escape(tokenName)}).ConfigureAwait(false);");
            sb.AppendLine($"{indent}if ({Escape(rowName)} is null)");
            EmitNotFound(indent + "    ");
            if (transactionName is not null)
                sb.AppendLine($"{indent}await {Escape(transactionName)}.CommitAsync({Escape(tokenName)}).ConfigureAwait(false);");
            afterCommit?.Invoke(sb, indent, rowName);
            sb.AppendLine($"{indent}return Results.Ok({Escape(rowName)});");
            return;
        }
        var fieldTargets = new (string Row, string Property)[view.Fields.Count];
        for (var sourceIndex = 0; sourceIndex < sources.Count; sourceIndex++) {
            var source = sources[sourceIndex];
            var sourceNames = projectionNames.Sources[(view.Name, source.Source.Name)];
            var dbName = dbNames[source.Producer.Entry.Domain.Name];
            var rowName = names.Unique("row");
            var alias = names.Unique("x");
            var propertyIndex = 0;
            for (var fieldIndex = 0; fieldIndex < view.Fields.Count; fieldIndex++) {
                var field = view.Fields[fieldIndex];
                if (!string.Equals(field.SourceName, source.Source.Name, StringComparison.Ordinal))
                    continue;
                fieldTargets[fieldIndex] = (rowName, sourceNames.Properties[propertyIndex++].PropertyName);
            }
            sb.AppendLine(
                $"{indent}var {Escape(rowName)} = await {Escape(dbName)}.Set<{source.EntityType}>().AsNoTracking()"
                + $".Where({Escape(alias)} => {Escape(alias)}.{source.KeyProperty} == {Escape(source.ParameterName)})"
                + $".{sourceNames.ExtensionName}()"
                + $".SingleOrDefaultAsync({Escape(tokenName)}).ConfigureAwait(false);");
            sb.AppendLine($"{indent}if ({Escape(rowName)} is null)");
            EmitNotFound(indent + "    ");
        }
        var finalArguments = string.Join(", ", fieldTargets.Select(target =>
            $"{Escape(target.Row)}.{Escape(target.Property)}"));
        if (transactionName is not null)
            sb.AppendLine($"{indent}await {Escape(transactionName)}.CommitAsync({Escape(tokenName)}).ConfigureAwait(false);");
        var responseName = names.Unique("response");
        sb.AppendLine($"{indent}var {Escape(responseName)} = new {dtoType}({finalArguments});");
        afterCommit?.Invoke(sb, indent, responseName);
        sb.AppendLine($"{indent}return Results.Ok({Escape(responseName)});");
    }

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

    private static CompositionProducer ResolveViewProducer(
        DomainEntry consumer,
        ViewSource source,
        IReadOnlyList<DomainEntry> domains) {
        var contract = consumer.Domain.ImportedContracts.FirstOrDefault(candidate =>
                candidate.EntityKeys.Any(key => string.Equals(key.Entity, source.Entity, StringComparison.Ordinal))
                || candidate.EntitySurfaces.Any(surface => string.Equals(surface.Entity, source.Entity, StringComparison.Ordinal)))
            ?? throw new InvalidOperationException(
                $"View source '{source.Entity}' in domain '{consumer.Domain.Name}' has no imported contract that owns it.");
        var producer = domains.FirstOrDefault(entry =>
                string.Equals(entry.Domain.Name, contract.SourceIdentifier, StringComparison.Ordinal)
                || string.Equals(entry.Domain.Name, contract.Name, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"View source '{source.Entity}' in domain '{consumer.Domain.Name}' names contract '{contract.Name}' "
                + $"({contract.SourceIdentifier}), which matches no compiled domain.");
        if (!producer.HasDbContext)
            throw new InvalidOperationException(
                $"View source '{source.Entity}' in domain '{consumer.Domain.Name}' targets producer domain "
                + $"'{producer.Domain.Name}', which has no generated DbContext.");
        return new CompositionProducer(
            producer,
            CSharpEmit.CSharpNamespace(producer.Domain),
            $"global::{CSharpEmit.CSharpNamespace(producer.Domain)}.{Escape(producer.Domain.Name + "DbContext")}");
    }

    private static string ViewProviderUse(CompositionProducer producer, string options, string builder) {
        var ids = producer.Entry.Domain.Extensions;
        var sqlite = ids.Contains("sqlite", StringComparer.Ordinal);
        var sqlServer = ids.Contains("sqlserver", StringComparer.Ordinal);
        if (sqlite && sqlServer)
            throw new InvalidOperationException(
                $"View producer domain '{producer.Entry.Domain.Name}' uses both sqlite and sqlserver; choose one provider.");
        if (sqlite) {
            var connectionName = EscapeViewString(producer.Entry.Domain.Name);
            return $"{options}.UseSqlite({builder}.Configuration.GetConnectionString(\"{connectionName}\") ?? \"Data Source=poly.db\")";
        }
        if (sqlServer) {
            var connectionName = EscapeViewString(producer.Entry.Domain.Name);
            var defaultConnection = EscapeViewString(
                $"Server=(localdb)\\mssqllocaldb;Database={producer.Entry.Domain.Name};Trusted_Connection=True");
            return $"{options}.UseSqlServer({builder}.Configuration.GetConnectionString(\"{connectionName}\") ?? \"{defaultConnection}\")";
        }
        if (ids.Contains("mysql", StringComparer.Ordinal))
            throw new InvalidOperationException(
                $"View producer domain '{producer.Entry.Domain.Name}' uses mysql, which the generated composition view host does not support; use sqlite, sqlserver, or no storage vendor (in-memory).");
        return $"{options}.UseInMemoryDatabase(\"{EscapeViewString(producer.Entry.Domain.Name)}\")";
    }

    private static string ViewNotFoundProblem(
        Domain domain,
        DomainView view,
        IReadOnlyList<FailureContractEntry>? routeFailures) {
        if (!view.NotFoundNull)
            return "global::Poly.Generated.Host.ProblemDetailsTransport.Status(404, \"Not Found\")";
        var code = ModeledFailureContract.ViewNotFoundCode(domain, view);
        var (status, alias) = ModeledFailureContract.ViewNotFound(domain, view, routeFailures);
        return alias is not null
            ? $"global::Poly.Generated.Host.ProblemDetailsTransport.Status({status}, \"Not Found\", null, \"{EscapeViewString(code)}\", \"{EscapeViewString(alias)}\")"
            : $"global::Poly.Generated.Host.ProblemDetailsTransport.Status({status}, \"Not Found\", null, \"{EscapeViewString(code)}\")";
    }

    private static string RouteScalarType(string domainTypeName) {
        if (domainTypeName == "Binary" || !ContractValueShape.IsBuiltInClrType(domainTypeName))
            throw new InvalidOperationException(
                $"View route parameter type '{domainTypeName}' has no scalar C# host mapping.");
        var clrType = ContractValueShape.ClrTypeName(domainTypeName);
        if (clrType == "byte[]")
            throw new InvalidOperationException(
                $"View route parameter type '{domainTypeName}' has no scalar C# host mapping.");
        return clrType;
    }

    private static string FactoryBaseName(string domainName) {
        var camel = DomainTypeMapping.ToCamelCase(domainName);
        var builder = new StringBuilder(camel.Length + 20);
        foreach (var character in camel)
            builder.Append(char.IsLetterOrDigit(character) || character == '_' ? character : '_');
        if (builder.Length == 0 || char.IsDigit(builder[0]))
            builder.Insert(0, '_');
        builder.Append("DbContextFactory");
        return builder.ToString();
    }

    private static string EscapeViewString(string text) {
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

    private static string Solution(IReadOnlyList<DomainEntry> domains, bool includeApiClient) {
        var sb = new StringBuilder();
        sb.AppendLine("<Solution>");
        sb.AppendLine("  <Project Path=\"Poly.Runtime/Poly.Runtime.csproj\" />");
        sb.AppendLine("  <Project Path=\"Contracts/Contracts.csproj\" />");
        sb.AppendLine("  <Project Path=\"Host/Host.csproj\" />");
        if (includeApiClient)
            sb.AppendLine("  <Project Path=\"ApiClient/ApiClient.csproj\" />");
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
        sb.AppendLine("    private ContractCallResult(bool succeeded, string? errorMessage, DomainFailureKind? errorKind, string? elementPath, string? guard, string? errorCode)");
        sb.AppendLine("    {");
        sb.AppendLine("        Succeeded = succeeded;");
        sb.AppendLine("        ErrorMessage = errorMessage;");
        sb.AppendLine("        ErrorKind = errorKind;");
        sb.AppendLine("        ElementPath = elementPath;");
        sb.AppendLine("        Guard = guard;");
        sb.AppendLine("        ErrorCode = errorCode;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public bool Succeeded { get; }");
        sb.AppendLine("    public string? ErrorMessage { get; }");
        sb.AppendLine("    public DomainFailureKind? ErrorKind { get; }");
        sb.AppendLine("    public string? ElementPath { get; }");
        sb.AppendLine("    public string? Guard { get; }");
        sb.AppendLine("    public string? ErrorCode { get; }");
        sb.AppendLine();
        sb.AppendLine("    public static ContractCallResult Success() => new(true, null, null, null, null, null);");
        sb.AppendLine();
        sb.AppendLine("    public static ContractCallResult Failure(");
        sb.AppendLine("        string message,");
        sb.AppendLine("        DomainFailureKind kind = DomainFailureKind.Constraint,");
        sb.AppendLine("        string? elementPath = null,");
        sb.AppendLine("        string? guard = null,");
        sb.AppendLine("        string? errorCode = null) =>");
        sb.AppendLine("        new(false, message ?? throw new ArgumentNullException(nameof(message)), kind, elementPath, guard, errorCode);");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("public sealed record ContractCallResult<T>");
        sb.AppendLine("{");
        sb.AppendLine("    private ContractCallResult(bool succeeded, T? value, string? errorMessage, DomainFailureKind? errorKind, string? elementPath, string? guard, string? errorCode)");
        sb.AppendLine("    {");
        sb.AppendLine("        Succeeded = succeeded;");
        sb.AppendLine("        Value = value;");
        sb.AppendLine("        ErrorMessage = errorMessage;");
        sb.AppendLine("        ErrorKind = errorKind;");
        sb.AppendLine("        ElementPath = elementPath;");
        sb.AppendLine("        Guard = guard;");
        sb.AppendLine("        ErrorCode = errorCode;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public bool Succeeded { get; }");
        sb.AppendLine("    public T? Value { get; }");
        sb.AppendLine("    public string? ErrorMessage { get; }");
        sb.AppendLine("    public DomainFailureKind? ErrorKind { get; }");
        sb.AppendLine("    public string? ElementPath { get; }");
        sb.AppendLine("    public string? Guard { get; }");
        sb.AppendLine("    public string? ErrorCode { get; }");
        sb.AppendLine();
        sb.AppendLine("    public static ContractCallResult<T> Success(T value) => new(true, value, null, null, null, null, null);");
        sb.AppendLine();
        sb.AppendLine("    public static ContractCallResult<T> Failure(");
        sb.AppendLine("        string message,");
        sb.AppendLine("        DomainFailureKind kind = DomainFailureKind.Constraint,");
        sb.AppendLine("        string? elementPath = null,");
        sb.AppendLine("        string? guard = null,");
        sb.AppendLine("        string? errorCode = null) =>");
        sb.AppendLine("        new(false, default, message ?? throw new ArgumentNullException(nameof(message)), kind, elementPath, guard, errorCode);");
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
        sb.AppendLine("    string SubscriptionId,");
        sb.AppendLine("    string ProducerDomain,");
        sb.AppendLine("    string ProducerEntity,");
        sb.AppendLine("    string ProducerKey,");
        sb.AppendLine("    long Version,");
        sb.AppendLine("    string IdempotencyKey,");
        sb.AppendLine("    string CarriedFieldsJson);");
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
    }

    private static string OwnerContracts(
        ImportedContract surface, IReadOnlySet<CrossDomainAccessPlan.AccessMemberReference> referencedAccess) {
        var ns = $"Poly.Generated.{Escape(OwnerNamespace(surface.Name))}";
        var body = new StringBuilder();
        body.AppendLine($"namespace {ns};");
        body.AppendLine();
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
        foreach (var namedType in surface.NamedTypes.OrderBy(t => t.Name, StringComparer.Ordinal)) {
            sb.AppendLine($"public readonly record struct {Escape(namedType.Name)}({MapType(namedType.BaseTypeName)} Value);");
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
                sb.AppendLine($"    public required {MapType(member.TypeName)} {Escape(member.Name)} {{ get; init; }}");
            sb.AppendLine("}");
            sb.AppendLine();
        }
        foreach (var valueType in surface.Types.OrderBy(t => t.Name, StringComparer.Ordinal)) {
            var members = ContractValueShape.Members(surface, valueType);
            sb.AppendLine($"public readonly record struct {Escape(valueType.Name)}");
            sb.AppendLine("{");
            foreach (var member in members) {
                var mapped = MapType(member.TypeName);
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
                    && ContractValueShape.IsContractOwnedType(surface, a.ResultType)
                    && a.Parameters.All(p => ContractValueShape.IsContractOwnedType(surface, p.TypeName)))
                .OrderBy(a => a.Name, StringComparer.Ordinal)) {
                var parameters = CrossDomainPorts.MethodParameters(key, action.Parameters);
                var parameterParts = parameters.Select(parameter =>
                    $"{MapType(parameter.TypeName)} {Escape(parameter.Name)}").ToList();
                if (action.UsesActor)
                    parameterParts.Add("global::Poly.Runtime.Principal? __principal = null");
                parameterParts.Add("CancellationToken ct = default");
                var parameterText = string.Join(", ", parameterParts);
                var result = action.ResultType is null
                    ? "DomainResult"
                    : $"DomainResult<{MapType(action.ResultType)}>";
                sb.AppendLine($"    Task<{result}> {Escape(CrossDomainPorts.ActionAsyncMethodName(action.Name))}({parameterText});");
            }
            foreach (var field in entitySurface.Fields
                .Where(f => referencedMethods.Contains(CrossDomainPorts.FieldMethodName(f.Name))
                    && ContractValueShape.IsContractOwnedType(surface, f.TypeName))
                .OrderBy(f => f.Name, StringComparer.Ordinal)) {
                var parameters = CrossDomainPorts.MethodParameters(key, []);
                var parameterText = string.Join(", ", parameters.Select(parameter =>
                    $"{MapType(parameter.TypeName)} {Escape(parameter.Name)}")
                    .Append("CancellationToken ct = default"));
                var fieldType = MapType(field.TypeName) + (field.IsOptional ? "?" : "");
                sb.AppendLine($"    Task<DomainResult<{fieldType}>> {Escape(CrossDomainPorts.FieldAsyncMethodName(field.Name))}({parameterText});");
            }
            foreach (var policy in entitySurface.Policies
                .Where(p => referencedMethods.Contains(CrossDomainPorts.PolicyMethodName(p)))
                .OrderBy(p => p, StringComparer.Ordinal)) {
                var parameters = CrossDomainPorts.MethodParameters(key, []);
                var parameterText = string.Join(", ", parameters.Select(parameter =>
                    $"{MapType(parameter.TypeName)} {Escape(parameter.Name)}")
                    .Append("CancellationToken ct = default"));
                sb.AppendLine($"    Task<DomainResult<bool>> {Escape(CrossDomainPorts.PolicyAsyncMethodName(policy))}({parameterText});");
            }
            sb.AppendLine("}");
            sb.AppendLine();
        }
        var bodyText = sb.ToString();
        var output = new StringBuilder();
        output.AppendLine("// <auto-generated/>");
        output.AppendLine();
        output.AppendLine("#nullable enable");
        output.AppendLine();
        if (UsesSystemContractType(bodyText))
            output.AppendLine("using System;");
        if (hasAccessInterfaces) {
            output.AppendLine("using System.Threading;");
            output.AppendLine("using System.Threading.Tasks;");
        }
        if (hasAccessInterfaces)
            output.AppendLine("using Poly.Runtime;");
        if (UsesSystemContractType(bodyText) || hasAccessInterfaces)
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
            .Select(unit => new DomainEntry(unit.Domain!))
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
                foreach (var namedType in surface.NamedTypes)
                    aliases.TryAdd(namedType.Name, $"{ns}.{Escape(namedType.Name)}");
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
            .Select(unit => new DomainEntry(unit.Domain!))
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
        if (unit.Domain is not { } domain || unit.Catalog is not { } catalog)
            return false;
        var scaffolding = catalog.Find(ArtifactId.Create([domain.Name], "scaffolding"));
        return scaffolding?.Payload is IReadOnlyList<TypeDefinitionNode> types
            && types.Any(type => !contractOwned.Contains(type.Name));
    }

    private sealed record SurfaceIndex(
        Dictionary<string, ImportedContract> ByContract,
        Dictionary<string, ImportedContract> ByDomain);

    private static SurfaceIndex BuildSurfaceIndex(IReadOnlyList<DomainEntry> domains) {
        var byContract = new Dictionary<string, ImportedContract>(StringComparer.Ordinal);
        var byDomain = new Dictionary<string, ImportedContract>(StringComparer.Ordinal);
        foreach (var entry in domains) {
            try {
                var surface = new InternalDomainProducer().ProduceFamily(entry.Domain);
                byContract[surface.Name] = surface;
                byDomain[entry.Domain.Name] = surface;
            }
            catch (InvalidOperationException) {
                // An unexportable domain contributes no cross-domain surface; it still gets its own project.
            }
        }
        return new SurfaceIndex(byContract, byDomain);
    }

    private static void EmitHost(
        StringBuilder sb,
        IReadOnlyList<DomainEntry> domains) {
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System.Collections.Generic;");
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
    }

    private sealed record CompositionActionPlan(
        Entity Entity,
        Action Action,
        IReadOnlyList<AccessAdapterEntry> Adapters,
        IReadOnlyList<AccessAdapterEntry> MutatingAdapters,
        bool MayMutate) {
        public string MethodName { get; init; } = "";
        public bool NeedsPrincipal { get; init; }
        public string? UnauthenticatedCode { get; init; }
        public string? ForbiddenCode { get; init; }
    }

    private sealed record CompositionCtorParameter(
        string CSharpType,
        string Name,
        bool IsRequired,
        string? DbContextType);

    private sealed record CompositionPlan(
        string ClassName, DomainEntry Entry, IReadOnlyList<CompositionActionPlan> Actions) {
        public IReadOnlyList<CompositionCtorParameter> CtorParameters { get; init; } = [];
    }

    private sealed record CompositionEmitResult(string Source, IReadOnlyList<CompositionPlan> Plans);

    private sealed record CompositionFactoryPlan(
        DomainEntry Producer, string ParameterName, string FieldName, string DbContextType);

    private sealed record CompositionDependencyPlan(
        string CSharpType, string ParameterName, bool IsRequired);

    private sealed record CompositionAdapterPlan(
        AccessAdapterEntry Adapter, string FieldName,
        IReadOnlyList<(string AdapterParameterName, string CompositionParameterName)> Dependencies);

    private sealed record CompositionCreateParameter(string Name, string TypeName);

    private static readonly HashSet<string> CompositionReservedTypeNames = new(StringComparer.Ordinal) {
        "ArgumentNullException", "CancellationToken", "DomainResult", "Func", "PolyRuntimeStorage",
        "Task", "WorkspaceTransactionScope",
        "bool", "byte", "decimal", "double", "float", "int", "long", "string",
        "DateOnly", "DateTime", "DateTimeOffset", "Guid", "TimeOnly", "TimeSpan",
    };

    private sealed record CompositionTypeReference(string? Namespace, string Name);

    private static CompositionEmitResult? EmitWorkspaceComposition(
        IReadOnlyList<DomainEntry> domains,
        SurfaceIndex surfaceIndex,
        IReadOnlyList<AccessAdapterEntry> accessAdapters,
        HashSet<string> usedHostTypeNames) {
        var adapterByInterface = new Dictionary<string, AccessAdapterEntry>(StringComparer.Ordinal);
        foreach (var adapter in accessAdapters)
            adapterByInterface.TryAdd(adapter.InterfaceName, adapter);

        var compositions = new List<CompositionPlan>();
        foreach (var entry in domains) {
            if (entry.HasDbContext || entry.Catalog?.CrossDomainPlan is not { } crossDomainPlan)
                continue;
            var actions = new List<CompositionActionPlan>();
            var actionEntityCounts = entry.Domain.Types.OfType<Entity>()
                .SelectMany(entity => CompositionActions(entity)
                    .Select(action => action.Name)
                    .Distinct(StringComparer.Ordinal)
                    .Select(name => (Name: name, Entity: entity.Name)))
                .GroupBy(item => item.Name, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.Select(item => item.Entity).Distinct(StringComparer.Ordinal).Count(),
                    StringComparer.Ordinal);
            foreach (var entity in entry.Domain.Types.OfType<Entity>()) {
                foreach (var group in CompositionActions(entity).GroupBy(action => action.Name, StringComparer.Ordinal)) {
                    var action = group.FirstOrDefault(candidate => candidate.Result.Members.Count > 0) ?? group.First();
                    var interfaces = crossDomainPlan.RequiredAccessInterfaces(entity.Name, action.Name);
                    if (interfaces.Count == 0 && action.Route is null)
                        continue;
                    var mutatingInterfaceNames = crossDomainPlan.MutatingAccessInterfaces(entity.Name, action.Name)
                        .ToHashSet(StringComparer.Ordinal);
                    var mayMutate = crossDomainPlan.ActionMayMutateAcrossDomain(entity.Name, action.Name);
                    var adapters = new List<AccessAdapterEntry>();
                    foreach (var interfaceName in interfaces) {
                        if (!adapterByInterface.TryGetValue(interfaceName, out var adapter))
                            throw new InvalidOperationException(
                                $"Cannot generate composition entry for '{entry.Domain.Name}.{entity.Name}.{action.Name}': "
                                + $"no access adapter is available for '{interfaceName}'. The producer domain must have a DbContext.");
                        if (!adapters.Any(candidate => string.Equals(
                                candidate.InterfaceName, adapter.InterfaceName, StringComparison.Ordinal)))
                            adapters.Add(adapter);
                    }
                    var orderedAdapters = adapters
                        .OrderBy(candidate => candidate.Producer.Domain.Name, StringComparer.Ordinal)
                        .ThenBy(candidate => candidate.InterfaceName, StringComparer.Ordinal)
                        .ToList();
                    var mutatingAdapters = orderedAdapters
                        .Where(candidate => mutatingInterfaceNames.Contains(candidate.InterfaceName))
                        .ToList();
                    if (mayMutate && mutatingAdapters.Count == 0)
                        throw new InvalidOperationException(
                            $"Cannot generate composition entry for '{entry.Domain.Name}.{entity.Name}.{action.Name}': "
                            + "the action mutates across domains but no mutating access interface is reached.");
                    var methodBase = actionEntityCounts[action.Name] == 1
                        ? CrossDomainAccessPlan.AsyncName(action.Name)
                        : entity.Name + CrossDomainAccessPlan.AsyncName(action.Name);
                    var invoked = InvokedActionNames(action.Effects);
                    var adapterNeedsPrincipal = orderedAdapters.Any(adapter =>
                        adapter.Surface.Actions.Any(candidate => candidate.UsesActor
                            && invoked.Contains(candidate.Name)));
                    var needsPrincipal = ModuleMethodNeedsPrincipal(entry, entity.Name, action.Name)
                        || adapterNeedsPrincipal;
                    (string? Unauth, string? Forbid) codes = (null, null);
                    if (needsPrincipal) {
                        codes = AuthFailureCodes(entry, entity.Name, action.Name);
                        foreach (var adapter in orderedAdapters) {
                            foreach (var candidate in adapter.Surface.Actions.Where(candidate =>
                                         candidate.UsesActor && invoked.Contains(candidate.Name))) {
                                var producerCodes = AuthFailureCodes(adapter.Producer, adapter.Surface.Entity, candidate.Name);
                                codes = (codes.Unauth ?? producerCodes.Unauth, codes.Forbid ?? producerCodes.Forbid);
                            }
                        }
                        codes = (codes.Unauth ?? codes.Forbid, codes.Forbid);
                    }
                    actions.Add(new CompositionActionPlan(entity, action, orderedAdapters, mutatingAdapters, mayMutate) {
                        MethodName = Escape(methodBase),
                        NeedsPrincipal = needsPrincipal,
                        UnauthenticatedCode = codes.Unauth,
                        ForbiddenCode = codes.Forbid,
                    });
                }
            }
            if (actions.Count == 0)
                continue;
            actions.Sort((left, right) => {
                var byEntity = string.CompareOrdinal(left.Entity.Name, right.Entity.Name);
                return byEntity != 0 ? byEntity : string.CompareOrdinal(left.Action.Name, right.Action.Name);
            });
            var className = AllocateHostTypeName(Escape(entry.Domain.Name) + "Composition", usedHostTypeNames);
            compositions.Add(new CompositionPlan(className, entry, actions));
        }
        if (compositions.Count == 0)
            return null;

        var resolvedTypes = new Dictionary<(string Domain, string TypeName), CompositionTypeReference>();
        void AddTypeUsage(Domain domain, string typeName) {
            var key = (domain.Name, typeName);
            if (!resolvedTypes.ContainsKey(key))
                resolvedTypes[key] = ResolveCompositionType(domain, typeName, surfaceIndex);
        }
        var createParametersByEntity = new Dictionary<(string Domain, string Entity), IReadOnlyList<CompositionCreateParameter>>();
        foreach (var composition in compositions) {
            foreach (var action in composition.Actions) {
                foreach (var parameter in action.Action.Parameters)
                    AddTypeUsage(composition.Entry.Domain, parameter.Type.TypeName);
                if (action.Action.Result.Members.Count > 0
                    && !composition.Entry.Domain.Views.Any(view => string.Equals(
                        view.Name, action.Action.Result.Members[0].Type.TypeName, StringComparison.Ordinal)))
                    AddTypeUsage(composition.Entry.Domain, action.Action.Result.Members[0].Type.TypeName);
                var key = (composition.Entry.Domain.Name, action.Entity.Name);
                if (!createParametersByEntity.TryGetValue(key, out var createParameters)) {
                    createParameters = RequiredCreateParameters(composition.Entry, action.Entity);
                    createParametersByEntity[key] = createParameters;
                    foreach (var createParameter in createParameters)
                        AddTypeUsage(composition.Entry.Domain, createParameter.TypeName);
                }
            }
        }
        var namespacesBySimple = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var resolved in resolvedTypes.Values) {
            if (resolved.Namespace is null)
                continue;
            if (!namespacesBySimple.TryGetValue(resolved.Name, out var namespaces))
                namespacesBySimple[resolved.Name] = namespaces = new HashSet<string>(StringComparer.Ordinal);
            namespaces.Add(resolved.Namespace);
        }
        var reservedTypeNames = new HashSet<string>(CompositionReservedTypeNames, StringComparer.Ordinal);
        reservedTypeNames.UnionWith(usedHostTypeNames);
        var shortTypeNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, namespaces) in namespacesBySimple) {
            if (namespaces.Count == 1 && !reservedTypeNames.Contains(name))
                shortTypeNames.Add(name);
        }
        string TypeText(Domain domain, string typeName) {
            var resolved = resolvedTypes[(domain.Name, typeName)];
            if (resolved.Namespace is null)
                return resolved.Name;
            return shortTypeNames.Contains(resolved.Name)
                ? resolved.Name
                : $"global::{resolved.Namespace}.{resolved.Name}";
        }
        var typeUsings = resolvedTypes.Values
            .Where(resolved => resolved.Namespace is not null && shortTypeNames.Contains(resolved.Name))
            .Select(resolved => resolved.Namespace!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var hasMutatingAction = compositions.Any(composition => composition.Actions.Any(action => action.MayMutate));

        var usingNamespaces = new List<string> { "System", "System.Threading", "System.Threading.Tasks" };
        if (hasMutatingAction) {
            usingNamespaces.Add("Microsoft.EntityFrameworkCore");
            usingNamespaces.Add("Microsoft.EntityFrameworkCore.Storage");
        }
        usingNamespaces.Add("Poly.Runtime");
        usingNamespaces.AddRange(typeUsings);
        usingNamespaces = [.. usingNamespaces
            .Distinct(StringComparer.Ordinal)
            .OrderBy(ns => ns.StartsWith("System", StringComparison.Ordinal) ? 0
                : ns.StartsWith("Microsoft", StringComparison.Ordinal) ? 1
                : ns.StartsWith("Poly", StringComparison.Ordinal) ? 2
                : 3)
            .ThenBy(ns => ns, StringComparer.Ordinal)];

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        foreach (var ns in usingNamespaces)
            sb.AppendLine($"using {ns};");
        sb.AppendLine();
        sb.AppendLine("namespace Poly.Generated.Host;");
        sb.AppendLine();

        for (var compositionIndex = 0; compositionIndex < compositions.Count; compositionIndex++) {
            var composition = compositions[compositionIndex];
            var entry = composition.Entry;
            var domain = entry.Domain;
            var className = composition.ClassName;
            var compositionAdapters = composition.Actions
                .SelectMany(action => action.Adapters)
                .GroupBy(adapter => adapter.InterfaceName, StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderBy(adapter => adapter.Producer.Domain.Name, StringComparer.Ordinal)
                .ThenBy(adapter => adapter.OwnerName, StringComparer.Ordinal)
                .ThenBy(adapter => adapter.ClassName, StringComparer.Ordinal)
                .ToList();
            var producers = compositionAdapters
                .Select(adapter => adapter.Producer)
                .GroupBy(producer => producer.Domain.Name, StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderBy(producer => producer.Domain.Name, StringComparer.Ordinal)
                .ToList();
            var usedConstructorNames = new HashSet<string>(StringComparer.Ordinal);
            var usedFieldNames = new HashSet<string>(StringComparer.Ordinal);
            var factories = new List<CompositionFactoryPlan>();
            var factoryByProducer = new Dictionary<string, CompositionFactoryPlan>(StringComparer.Ordinal);
            foreach (var producer in producers) {
                var baseName = Escape(DomainTypeMapping.ToCamelCase(producer.Domain.Name) + "DbContextFactory");
                var parameterName = baseName;
                var suffix = 2;
                while (!usedConstructorNames.Add(parameterName))
                    parameterName = baseName + suffix++;
                var fieldBase = FieldName(parameterName);
                var fieldName = fieldBase;
                suffix = 2;
                while (!usedFieldNames.Add(fieldName))
                    fieldName = fieldBase + suffix++;
                var producerNamespace = $"global::{Escape(CSharpEmit.CSharpNamespace(producer.Domain))}";
                var factory = new CompositionFactoryPlan(
                    producer, parameterName, fieldName,
                    $"{producerNamespace}.{Escape(producer.Domain.Name)}DbContext");
                factories.Add(factory);
                factoryByProducer[producer.Domain.Name] = factory;
            }

            var adapterPlans = new List<CompositionAdapterPlan>();
            var adapterByFieldInterface = new Dictionary<string, CompositionAdapterPlan>(StringComparer.Ordinal);
            var dependencyIndexByType = new Dictionary<string, int>(StringComparer.Ordinal);
            var dependencies = new List<CompositionDependencyPlan>();
            foreach (var adapter in compositionAdapters) {
                var stem = adapter.InterfaceName.Length > 1
                    && adapter.InterfaceName[0] == 'I'
                    && char.IsUpper(adapter.InterfaceName[1])
                        ? adapter.InterfaceName[1..]
                        : adapter.InterfaceName;
                var fieldBase = "_" + Escape(DomainTypeMapping.ToCamelCase(stem));
                var fieldName = fieldBase;
                var suffix = 2;
                while (!usedFieldNames.Add(fieldName))
                    fieldName = fieldBase + suffix++;
                var dependencyArgs = new List<(string, string)>();
                foreach (var dependency in RequiredAdapterDependencies(adapter)) {
                    if (!dependencyIndexByType.TryGetValue(dependency.CSharpType, out var dependencyIndex)) {
                        var baseName = Escape(dependency.ParameterName);
                        var compositionParameter = baseName;
                        suffix = 2;
                        while (!usedConstructorNames.Add(compositionParameter))
                            compositionParameter = baseName + suffix++;
                        dependencyIndex = dependencies.Count;
                        dependencyIndexByType[dependency.CSharpType] = dependencyIndex;
                        dependencies.Add(new CompositionDependencyPlan(
                            dependency.CSharpType, compositionParameter, !dependency.IsOptional));
                    }
                    else if (!dependency.IsOptional && !dependencies[dependencyIndex].IsRequired) {
                        dependencies[dependencyIndex] = dependencies[dependencyIndex] with { IsRequired = true };
                    }
                    dependencyArgs.Add((Escape(dependency.ParameterName), dependencies[dependencyIndex].ParameterName));
                }
                var adapterPlan = new CompositionAdapterPlan(adapter, fieldName, dependencyArgs);
                adapterPlans.Add(adapterPlan);
                adapterByFieldInterface[adapter.InterfaceName] = adapterPlan;
            }
            var orderedDependencies = dependencies
                .OrderBy(dependency => dependency.IsRequired ? 0 : 1)
                .ThenBy(dependency => dependency.ParameterName, StringComparer.Ordinal)
                .ToList();
            var ctorParameters = new List<CompositionCtorParameter>();
            foreach (var factory in factories)
                ctorParameters.Add(new CompositionCtorParameter(
                    $"Func<{factory.DbContextType}>", factory.ParameterName, IsRequired: true,
                    factory.DbContextType));
            foreach (var dependency in orderedDependencies)
                ctorParameters.Add(new CompositionCtorParameter(
                    dependency.CSharpType, dependency.ParameterName, dependency.IsRequired, null));
            compositions[compositionIndex] = composition with { CtorParameters = ctorParameters };
            var coordinatorProducers = composition.Actions
                .Where(action => action.MayMutate)
                .Select(action => action.MutatingAdapters
                    .OrderBy(adapter => adapter.Producer.Domain.Name, StringComparer.Ordinal)
                    .ThenBy(adapter => adapter.InterfaceName, StringComparer.Ordinal)
                    .First().Producer.Domain.Name)
                .ToHashSet(StringComparer.Ordinal);

            sb.AppendLine($"public sealed class {className}");
            sb.AppendLine("{");
            foreach (var factory in factories.Where(factory => coordinatorProducers.Contains(factory.Producer.Domain.Name)))
                sb.AppendLine($"    private readonly Func<{factory.DbContextType}> {factory.FieldName};");
            foreach (var adapter in adapterPlans)
                sb.AppendLine($"    private readonly {adapter.Adapter.ClassName} {adapter.FieldName};");
            sb.AppendLine();
            var constructorParameters = new List<string>();
            foreach (var factory in factories)
                constructorParameters.Add($"Func<{factory.DbContextType}> {factory.ParameterName}");
            foreach (var dependency in orderedDependencies) {
                constructorParameters.Add(dependency.IsRequired
                    ? $"{dependency.CSharpType} {dependency.ParameterName}"
                    : $"{dependency.CSharpType}? {dependency.ParameterName} = null");
            }
            if (constructorParameters.Count == 0) {
                sb.AppendLine($"    public {className}()");
            }
            else {
                sb.AppendLine($"    public {className}(");
                for (var index = 0; index < constructorParameters.Count; index++)
                    sb.AppendLine($"        {constructorParameters[index]}{(index < constructorParameters.Count - 1 ? "," : ")")}");
            }
            sb.AppendLine("    {");
            foreach (var factory in factories)
                sb.AppendLine($"        ArgumentNullException.ThrowIfNull({factory.ParameterName});");
            foreach (var dependency in orderedDependencies.Where(dependency => dependency.IsRequired))
                sb.AppendLine($"        ArgumentNullException.ThrowIfNull({dependency.ParameterName});");
            foreach (var factory in factories.Where(factory => coordinatorProducers.Contains(factory.Producer.Domain.Name)))
                sb.AppendLine($"        {factory.FieldName} = {factory.ParameterName};");
            foreach (var adapter in adapterPlans) {
                var arguments = new List<string> {
                    factoryByProducer[adapter.Adapter.Producer.Domain.Name].ParameterName,
                };
                foreach (var (adapterParameter, compositionParameter) in adapter.Dependencies)
                    arguments.Add($"{adapterParameter}: {compositionParameter}");
                sb.AppendLine($"        {adapter.FieldName} = new {adapter.Adapter.ClassName}({string.Join(", ", arguments)});");
            }
            sb.AppendLine("    }");

            foreach (var actionPlan in composition.Actions) {
                var action = actionPlan.Action;
                var entity = actionPlan.Entity;
                var methodName = actionPlan.MethodName;
                var portNames = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var adapter in actionPlan.Adapters)
                    portNames[adapter.InterfaceName] = CompositionPortName(domain, adapter.InterfaceName, action);
                var usedParameterNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var parameter in action.Parameters)
                    usedParameterNames.Add(Escape(parameter.Name));
                if (actionPlan.NeedsPrincipal)
                    usedParameterNames.Add("__principal");
                foreach (var portName in portNames.Values)
                    usedParameterNames.Add(Escape(portName));
                var createParameters = createParametersByEntity[(domain.Name, entity.Name)];
                var createParameterNames = new List<(string Label, string Variable)>();
                foreach (var createParameter in createParameters) {
                    var label = Escape(createParameter.Name);
                    var variableBase = label;
                    var variable = variableBase;
                    var suffix = 2;
                    while (!usedParameterNames.Add(variable))
                        variable = variableBase + suffix++;
                    createParameterNames.Add((label, variable));
                }
                var ctName = "ct";
                for (var suffix = 2; usedParameterNames.Contains(ctName); suffix++)
                    ctName = "ct" + suffix;
                var methodParameters = new List<string>();
                for (var index = 0; index < createParameters.Count; index++) {
                    var createParameter = createParameters[index];
                    methodParameters.Add($"{TypeText(domain, createParameter.TypeName)} {createParameterNames[index].Variable}");
                }
                foreach (var parameter in action.Parameters)
                    methodParameters.Add($"{TypeText(domain, parameter.Type.TypeName)} {Escape(parameter.Name)}");
                if (actionPlan.NeedsPrincipal)
                    methodParameters.Add("global::Poly.Runtime.Principal? __principal = null");
                methodParameters.Add($"CancellationToken {Escape(ctName)} = default");
                var resultType = action.Result.Members.Count == 0
                    || domain.Views.Any(view => string.Equals(
                        view.Name, action.Result.Members[0].Type.TypeName, StringComparison.Ordinal))
                    ? "DomainResult"
                    : $"DomainResult<{TypeText(domain, action.Result.Members[0].Type.TypeName)}>";
                var callArguments = new List<string>(
                    action.Parameters.Select(parameter => Escape(parameter.Name)));
                foreach (var adapter in actionPlan.Adapters) {
                    callArguments.Add(
                        $"{Escape(portNames[adapter.InterfaceName])}: {adapterByFieldInterface[adapter.InterfaceName].FieldName}");
                }
                if (actionPlan.NeedsPrincipal)
                    callArguments.Add("__principal: __principal");
                callArguments.Add($"{Escape(ctName)}: {Escape(ctName)}");
                var createArgumentList = string.Join(", ", createParameterNames.Select(parameter =>
                    $"{parameter.Label}: {parameter.Variable}"));
                var createCall = $"{CompositionEntityTypeName(domain, entity)}.Create({createArgumentList})";
                var failureResultType = resultType;
                string ActionCall(string entityVariable) =>
                    $"await {entityVariable}.{Escape(CrossDomainAccessPlan.AsyncName(action.Name))}({string.Join(", ", callArguments)}).ConfigureAwait(false)";
                sb.AppendLine();
                sb.AppendLine($"    public async Task<{resultType}> {methodName}({string.Join(", ", methodParameters)})");
                sb.AppendLine("    {");
                sb.AppendLine($"        var __created = {createCall};");
                sb.AppendLine("        if (!__created.IsSuccess)");
                sb.AppendLine($"            return {failureResultType}.Failure(__created.Error!);");
                sb.AppendLine("        var __entity = __created.Value!;");
                if (!actionPlan.MayMutate) {
                    sb.AppendLine($"        return {ActionCall("__entity")};");
                }
                else {
                    var coordinator = actionPlan.MutatingAdapters
                        .OrderBy(adapter => adapter.Producer.Domain.Name, StringComparer.Ordinal)
                        .ThenBy(adapter => adapter.InterfaceName, StringComparer.Ordinal)
                        .First();
                    var coordinatorFactory = factoryByProducer[coordinator.Producer.Domain.Name];
                    sb.AppendLine("        if (WorkspaceTransactionScope.CurrentTransaction is not null)");
                    sb.AppendLine("            return " + ActionCall("__entity") + ";");
                    sb.AppendLine($"        await using var __db = {coordinatorFactory.FieldName}();");
                    sb.AppendLine($"        await using var __transaction = await __db.Database.BeginTransactionAsync({Escape(ctName)}).ConfigureAwait(false);");
                    sb.AppendLine("        using var __scope = WorkspaceTransactionScope.Enter(__transaction.GetDbTransaction());");
                    sb.AppendLine("        try");
                    sb.AppendLine("        {");
                    sb.AppendLine($"            var __result = {ActionCall("__entity")};");
                    sb.AppendLine("            if (!__result.IsSuccess)");
                    sb.AppendLine("            {");
                    sb.AppendLine("                await PolyRuntimeStorage.RollbackQuietlyAsync(__transaction).ConfigureAwait(false);");
                    sb.AppendLine("                __db.ChangeTracker.Clear();");
                    sb.AppendLine("                return __result;");
                    sb.AppendLine("            }");
                    sb.AppendLine($"            await __transaction.CommitAsync({Escape(ctName)}).ConfigureAwait(false);");
                    sb.AppendLine("            return __result;");
                    sb.AppendLine("        }");
                    sb.AppendLine("        catch");
                    sb.AppendLine("        {");
                    sb.AppendLine("            await PolyRuntimeStorage.RollbackQuietlyAsync(__transaction).ConfigureAwait(false);");
                    sb.AppendLine("            __db.ChangeTracker.Clear();");
                    sb.AppendLine("            throw;");
                    sb.AppendLine("        }");
                }
                sb.AppendLine("    }");
            }
            sb.AppendLine("}");
            sb.AppendLine();
        }
        return new CompositionEmitResult(sb.ToString(), compositions);
    }

    private static IReadOnlyList<HandlerDependency> RequiredAdapterDependencies(AccessAdapterEntry entry) {
        var surface = entry.Surface;
        var referencedActions = surface.Actions
            .Where(action => entry.ReferencedMethods.Contains(CrossDomainPorts.ActionMethodName(action.Name))
                && ContractValueShape.IsContractOwnedType(entry.OwnerSurface, action.ResultType)
                && action.Parameters.All(parameter => ContractValueShape.IsContractOwnedType(entry.OwnerSurface, parameter.TypeName)))
            .ToList();
        var referencedPolicies = surface.Policies
            .Where(policy => entry.ReferencedMethods.Contains(CrossDomainPorts.PolicyMethodName(policy)))
            .ToList();
        var needsActions = referencedActions.Count > 0;
        var needsQueries = referencedPolicies.Any(policy => !IsSelfOnlyPolicy(entry.Producer, surface.Entity, policy));
        var actionDependencies = needsActions ? entry.ActionDependencies : [];
        var queryDependencies = needsQueries ? entry.QueryDependencies : [];
        return [.. actionDependencies.Concat(queryDependencies)
            .GroupBy(dependency => dependency.ParameterName + "\0" + dependency.InterfaceName, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(dependency => dependency.IsOptional)
            .ThenBy(dependency => dependency.ParameterName, StringComparer.Ordinal)];
    }

    private static string CompositionPortName(Domain domain, string interfaceName, Action action) {
        foreach (var contract in domain.ImportedContracts.OrderBy(candidate => candidate.Name, StringComparer.Ordinal)) {
            foreach (var surface in contract.EntitySurfaces) {
                if (!string.Equals(CrossDomainPorts.InterfaceName(contract, surface), interfaceName, StringComparison.Ordinal))
                    continue;
                var reserved = new HashSet<string>(action.Parameters.Select(parameter => parameter.Name), StringComparer.Ordinal) {
                    "db",
                };
                return CrossDomainPorts.ParameterName(contract, surface, reserved);
            }
        }
        throw new InvalidOperationException(
            $"Cannot generate composition call for '{action.Name}': interface '{interfaceName}' is not an imported entity access surface.");
    }

    private static IEnumerable<Action> CompositionActions(Entity entity) =>
        entity.InitialStage is { } initialStage
            ? entity.Actions.Concat(initialStage.Actions)
            : entity.Actions;

    private static string CompositionEntityTypeName(Domain domain, Entity entity) =>
        $"global::{CSharpEmit.CSharpNamespace(domain)}.{Escape(entity.Name)}";

    private static IReadOnlyList<CompositionCreateParameter> RequiredCreateParameters(DomainEntry entry, Entity entity) {
        var type = ProducerTypes(entry).FirstOrDefault(candidate =>
            string.Equals(candidate.Name, entity.Name, StringComparison.Ordinal));
        var create = type?.Methods?.FirstOrDefault(method =>
            string.Equals(method.Name, "Create", StringComparison.Ordinal));
        if (create is null)
            throw new InvalidOperationException(
                $"Cannot generate composition entry for '{entry.Domain.Name}.{entity.Name}': the generated entity has no Create factory.");
        var result = new List<CompositionCreateParameter>();
        foreach (var parameter in create.Parameters ?? []) {
            if (parameter.DefaultValue is not null)
                continue;
            var typeName = CreateParameterTypeName(parameter.TypeReference)
                ?? throw new InvalidOperationException(
                    $"Cannot generate composition entry for '{entry.Domain.Name}.{entity.Name}': Create parameter '{parameter.Name}' has no resolved type.");
            result.Add(new CompositionCreateParameter(parameter.Name, typeName));
        }
        return result;
    }

    private static string? CreateParameterTypeName(Poly.AbstractSyntax.Node? typeReference) {
        switch (typeReference) {
            case OptionalTypeReference optional:
                return CreateParameterTypeName(optional.InnerType) + "?";
            case TypeDefinitionReference { TypeDefinition: var definition }:
                return CSharpTypeNames.SpellingOf(definition)
                    ?? Escape(definition.FullName);
            case NamedTypeReference named:
                return named.TypeName;
            case TypeReference reference:
                return reference.TypeName;
            default:
                return null;
        }
    }

    private static readonly HashSet<string> CompositionClrTypeNames = new(StringComparer.Ordinal) {
        "bool", "byte", "byte[]", "sbyte", "short", "ushort", "int", "uint", "long", "ulong",
        "float", "double", "decimal", "char", "string", "object",
        "DateOnly", "DateTime", "DateTimeOffset", "Guid", "TimeOnly", "TimeSpan",
    };

    private static CompositionTypeReference ResolveCompositionType(
        Domain domain, string typeName, SurfaceIndex surfaceIndex) {
        if (ContractValueShape.IsBuiltInClrType(typeName))
            return new CompositionTypeReference(null, ContractValueShape.ClrTypeName(typeName));
        if (CompositionClrTypeNames.Contains(typeName))
            return new CompositionTypeReference(null, typeName);
        var clr = ContractValueShape.ClrTypeName(typeName);
        if (surfaceIndex.ByDomain.TryGetValue(domain.Name, out var ownSurface)
            && SurfaceOwnsType(ownSurface, typeName)) {
            return new CompositionTypeReference(
                $"Poly.Generated.{Escape(OwnerNamespace(ownSurface.Name))}", Escape(clr));
        }
        foreach (var contract in domain.ImportedContracts.OrderBy(candidate => candidate.Name, StringComparer.Ordinal)) {
            if (surfaceIndex.ByContract.TryGetValue(contract.Name, out var surface)
                && SurfaceOwnsType(surface, typeName)) {
                return new CompositionTypeReference(
                    $"Poly.Generated.{Escape(OwnerNamespace(surface.Name))}", Escape(clr));
            }
        }
        return new CompositionTypeReference(CSharpEmit.CSharpNamespace(domain), Escape(typeName));
    }

    private static bool SurfaceOwnsType(ImportedContract surface, string typeName) =>
        surface.Enums.Any(candidate => string.Equals(candidate.Name, typeName, StringComparison.Ordinal))
        || surface.Types.Any(candidate => string.Equals(candidate.Name, typeName, StringComparison.Ordinal))
        || surface.NamedTypes.Any(candidate => string.Equals(candidate.Name, typeName, StringComparison.Ordinal))
        || surface.EntityKeys.Any(candidate => string.Equals(candidate.ReferenceTypeName, typeName, StringComparison.Ordinal));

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
    /// Re-emits each producer domain whose composite-key policy queries are narrowed by the
    /// workspace's actual cross-domain references, so unused <c>ByKeyAsync</c> policy methods
    /// are not left in generated handlers.
    /// </summary>
    internal static void ReprintCrossDomainProducerHandlers(IList<CompileResult> units) {
        ArgumentNullException.ThrowIfNull(units);
        var domains = units
            .Where(unit => unit.Domain is not null)
            .Select(unit => new DomainEntry(
                unit.Domain!, HasGeneratedHandlers(unit),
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
                domain, unit.Analysis.RequireClean(), unit.AsyncSubscriptionHookInterfaces, needed,
                includeRuntimeSource: false);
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
            var plan = unit.Catalog.CrossDomainPlan;
            if (plan is null) {
                var moduleAnalysis = unit.Session is not null && unit.Analysis is not null
                    ? unit.Session.Compile(unit.Domain, unit.Analysis.RequireClean()).VmAnalysis
                    : DomainSession.AnalyzeModule(CatalogTypes(unit.Catalog), CSharpTypeSystem.Shared);
                plan = unit.Catalog.GetOrCreateCrossDomainPlan(
                    unit.Domain, moduleAnalysis, unit.AsyncSubscriptionHookInterfaces);
            }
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
        IReadOnlySet<CrossDomainAccessPlan.AccessMemberReference> referencedAccess,
        HashSet<string> usedHostTypeNames) {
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
                        AllocateHostTypeName(AccessAdapterClassName(interfaceName), usedHostTypeNames),
                        actionDeps, queryDeps, referencedMethods));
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

    private static string AllocateHostTypeName(string baseName, HashSet<string> used) {
        var name = baseName;
        for (var suffix = 2; !used.Add(name); suffix++)
            name = baseName + suffix;
        return name;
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

    private static bool AdapterReadsCache(AccessAdapterEntry entry) =>
        entry.Surface.Fields.Any(field =>
                entry.ReferencedMethods.Contains(CrossDomainPorts.FieldMethodName(field.Name))
                && ContractValueShape.IsContractOwnedType(entry.OwnerSurface, field.TypeName))
            || entry.Surface.Policies.Any(policy =>
                entry.ReferencedMethods.Contains(CrossDomainPorts.PolicyMethodName(policy)));

    private static void EmitAccessAdapter(StringBuilder sb, AccessAdapterEntry entry, bool includeCrossDomainReadCache) {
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
                && ContractValueShape.IsContractOwnedType(entry.OwnerSurface, a.ResultType)
                && a.Parameters.All(p => ContractValueShape.IsContractOwnedType(entry.OwnerSurface, p.TypeName)))
            .OrderBy(a => a.Name, StringComparer.Ordinal)
            .ToList();
        var referencedFields = surface.Fields
            .Where(f => entry.ReferencedMethods.Contains(CrossDomainPorts.FieldMethodName(f.Name))
                && ContractValueShape.IsContractOwnedType(entry.OwnerSurface, f.TypeName))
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
        var requiredDeps = allDeps.Where(dep => !dep.IsOptional).ToList();
        void AppendDependencyChecks() {
            foreach (var dep in requiredDeps)
                sb.AppendLine($"        ArgumentNullException.ThrowIfNull({DepParamName(dep)});");
        }
        if (needsActions || needsQueries) {
            sb.AppendLine($"    public {entry.ClassName}(Func<{dbContextType}> dbContextFactory{CtorExtraParameters()})");
            sb.Append($"        : this(dbContextFactory");
            if (needsActions)
                sb.Append($", db => new {actionsType}({FactoryArgs(actionDeps)})");
            if (needsQueries)
                sb.Append($", db => new {queriesType}({FactoryArgs(queryDeps)})");
            sb.AppendLine(")");
            sb.AppendLine("    {");
            AppendDependencyChecks();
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
        var producerDomainLiteral = EscapeString(producer.Name);
        var entityLiteral = EscapeString(surface.Entity);
        const string InlineAttribute =
            "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]";
        void EmitTracedMethodPair(string methodName, string taskType, string declarations, string arguments, string member) {
            var escapedName = Escape(methodName);
            var coreName = Escape(methodName + "Core");
            sb.AppendLine();
            sb.AppendLine($"    {InlineAttribute}");
            sb.AppendLine($"    public {taskType} {escapedName}({declarations}) =>");
            sb.AppendLine("        PolyRuntimeTracing.IsEnabled()");
            sb.AppendLine($"            ? PolyRuntimeTracing.TraceCrossDomainCallAsync(\"{producerDomainLiteral}\", \"{entityLiteral}\", \"{EscapeString(member)}\", ct, () => {coreName}({arguments}))");
            sb.AppendLine($"            : {coreName}({arguments});");
            sb.AppendLine();
            sb.AppendLine($"    private async {taskType} {coreName}({declarations})");
            sb.AppendLine("    {");
        }
        void EmitCoreClose() {
            sb.AppendLine("    }");
        }
        void EmitKeyGuard(string resultType, string indent) {
            if (nullableKeyNames.Count == 0)
                return;
            sb.AppendLine($"{indent}if ({string.Join(" || ", nullableKeyNames.Select(name => $"{name} is null"))})");
            sb.AppendLine($"{indent}    return {resultType}.Failure(DomainFailure.MissingTarget(\"{EscapeString(surface.Entity)} not found.\", \"{EscapeString(CrossDomainPorts.MissingTargetPath(key))}\"));");
        }
        var keyArgumentList = string.Join(", ", key.KeyFields.Select(field => Escape(field.Name)));
        var entityType = $"{producerNamespace}.{Escape(surface.Entity)}";

        foreach (var action in referencedActions) {
            var parameters = CrossDomainPorts.MethodParameters(key, action.Parameters);
            var declarationParts = parameters.Select(p =>
                $"{ContractTypeName(p.TypeName, owner)} {Escape(p.Name)}").ToList();
            if (action.UsesActor)
                declarationParts.Add("global::Poly.Runtime.Principal? __principal = null");
            declarationParts.Add("CancellationToken ct = default");
            var declarations = string.Join(", ", declarationParts);
            var resultType = action.ResultType is null
                ? "DomainResult"
                : $"DomainResult<{ContractTypeName(action.ResultType, owner)}>";
            var argumentParts = parameters.Select(p => Escape(p.Name)).ToList();
            if (action.UsesActor)
                argumentParts.Add("__principal");
            argumentParts.Add("ct");
            var arguments = string.Join(", ", argumentParts);
            var handlerName = Escape(DomainTypeMapping.ToPascalCase(action.Name)
                + (key.KeyFields.Count == 1 ? "Async" : "ByKeyAsync"));
            EmitTracedMethodPair(CrossDomainPorts.ActionAsyncMethodName(action.Name),
                $"Task<{resultType}>", declarations, arguments, action.Name);
            EmitKeyGuard(resultType, "        ");
            if (!action.IsReadOnly && includeCrossDomainReadCache)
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
                sb.AppendLine($"        var __result = await PolyRuntimeStorage.RunCommitGroupTransactionAsync(db, async () => await actions.{handlerName}({arguments}).ConfigureAwait(false), ct).ConfigureAwait(false);");
                if (includeCrossDomainReadCache)
                    sb.AppendLine("        CrossDomainReadCache.Invalidate();");
                sb.AppendLine("        return __result;");
            }
            else {
                sb.AppendLine($"        return await actions.{handlerName}({arguments}).ConfigureAwait(false);");
            }
            EmitCoreClose();
        }
        foreach (var field in referencedFields) {
            var keyParameters = CrossDomainPorts.MethodParameters(key, []);
            var declarations = string.Join(", ", keyParameters.Select(p =>
                $"{ContractTypeName(p.TypeName, owner)} {Escape(p.Name)}")
                .Append("CancellationToken ct = default"));
            var arguments = string.Join(", ", keyParameters.Select(p => Escape(p.Name)).Append("ct"));
            var fieldType = ContractTypeName(field.TypeName, owner) + (field.IsOptional ? "?" : "");
            var predicate = string.Join(" && ", key.KeyFields.Select(keyField =>
                $"x.{Escape(DomainTypeMapping.ToPascalCase(keyField.Name))} == {Escape(keyField.Name)}"));
            var propertyName = Escape(DomainTypeMapping.ToPascalCase(field.Name));
            EmitTracedMethodPair(CrossDomainPorts.FieldAsyncMethodName(field.Name),
                $"Task<DomainResult<{fieldType}>>", declarations, arguments, field.Name);
            EmitKeyGuard($"DomainResult<{fieldType}>", "        ");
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
            EmitCoreClose();
        }
        foreach (var policy in inMemoryPolicies.OrderBy(p => p, StringComparer.Ordinal)) {
            var keyParameters = CrossDomainPorts.MethodParameters(key, []);
            var declarations = string.Join(", ", keyParameters.Select(p =>
                $"{ContractTypeName(p.TypeName, owner)} {Escape(p.Name)}")
                .Append("CancellationToken ct = default"));
            var arguments = string.Join(", ", keyParameters.Select(p => Escape(p.Name)).Append("ct"));
            var predicate = string.Join(" && ", key.KeyFields.Select(keyField =>
                $"x.{Escape(DomainTypeMapping.ToPascalCase(keyField.Name))} == {Escape(keyField.Name)}"));
            EmitTracedMethodPair(CrossDomainPorts.PolicyAsyncMethodName(policy),
                "Task<DomainResult<bool>>", declarations, arguments, policy);
            EmitKeyGuard("DomainResult<bool>", "        ");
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
            EmitCoreClose();
        }
        foreach (var policy in queryPolicies) {
            var keyParameters = CrossDomainPorts.MethodParameters(key, []);
            var declarations = string.Join(", ", keyParameters.Select(p =>
                $"{ContractTypeName(p.TypeName, owner)} {Escape(p.Name)}")
                .Append("CancellationToken ct = default"));
            var arguments = string.Join(", ", keyParameters.Select(p => Escape(p.Name)).Append("ct"));
            var queryName = Escape(DomainTypeMapping.ToPascalCase(policy)
                + (key.KeyFields.Count == 1 ? "Async" : "ByKeyAsync"));
            EmitTracedMethodPair(CrossDomainPorts.PolicyAsyncMethodName(policy),
                "Task<DomainResult<bool>>", declarations, arguments, policy);
            EmitKeyGuard("DomainResult<bool>", "        ");
            sb.AppendLine($"        var __cacheKey = CrossDomainReadCache.CacheKey(\"{EscapeString(entry.InterfaceName + ".Policy." + policy)}\", {keyArgumentList});");
            sb.AppendLine("        if (CrossDomainReadCache.TryGet<DomainResult<bool>>(__cacheKey, out var __cached))");
            sb.AppendLine("            return __cached!;");
            sb.AppendLine("        using var db = _dbContextFactory();");
            sb.AppendLine("        PolyRuntimeStorage.JoinAmbientTransaction(db);");
            sb.AppendLine("        var queries = _queriesFactory(db);");
            sb.AppendLine($"        var __result = await queries.{queryName}({arguments}).ConfigureAwait(false);");
            sb.AppendLine("        CrossDomainReadCache.Set(__cacheKey, __result);");
            sb.AppendLine("        return __result;");
            EmitCoreClose();
        }
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private sealed record SubscriptionAdapterEntry(
        SubscriptionHook Hook,
        DomainEntry Producer,
        DomainEntry Consumer,
        string InterfaceName,
        string ClassName,
        string ConsumerMethodName,
        IReadOnlyList<HandlerDependency> Dependencies);

    private static List<SubscriptionAdapterEntry> BuildSubscriptionAdapters(
        IReadOnlyList<DomainEntry> domains,
        IReadOnlyDictionary<string, ImportedContract> surfaces,
        HashSet<string> usedHostTypeNames) {
        var entries = new List<SubscriptionAdapterEntry>();
        var planEntriesByDomain = new Dictionary<string, IReadOnlyList<SubscriptionPlanEntry>>(StringComparer.Ordinal);
        var stemsByConsumerEntity = new Dictionary<(string Domain, string Entity), IReadOnlyDictionary<string, string>>();
        foreach (var producer in domains) {
            foreach (var hook in (producer.SubscriptionHooks ?? [])
                .Where(candidate => string.Equals(candidate.ProducerDomainName, producer.Domain.Name, StringComparison.Ordinal))
                .OrderBy(candidate => SubscriptionHookFacts.InterfaceName(candidate), StringComparer.Ordinal)
                .ThenBy(candidate => candidate.SubscriptionId, StringComparer.Ordinal)) {
                var consumer = domains.FirstOrDefault(candidate =>
                    string.Equals(candidate.Domain.Name, hook.ConsumerDomainName, StringComparison.Ordinal));
                if (consumer is null)
                    continue;
                var interfaceName = SubscriptionHookFacts.InterfaceName(hook);
                var className = AllocateHostTypeName(AccessAdapterClassName(interfaceName), usedHostTypeNames);
                if (!planEntriesByDomain.TryGetValue(consumer.Domain.Name, out var planEntries)) {
                    planEntries = consumer.Analysis?
                        .GetMetadata<DomainSubscriptionPlanMetadata>(consumer.Domain)?.Entries ?? [];
                    planEntriesByDomain[consumer.Domain.Name] = planEntries;
                }
                var planEntry = planEntries.FirstOrDefault(candidate =>
                    string.Equals(candidate.SubscriptionId, hook.SubscriptionId, StringComparison.Ordinal));
                var consumerEntity = consumer.Domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, hook.ConsumerEntityName, StringComparison.Ordinal));
                string consumerMethod;
                if (planEntry is not null && consumerEntity is not null) {
                    var stemKey = (consumer.Domain.Name, consumerEntity.Name);
                    if (!stemsByConsumerEntity.TryGetValue(stemKey, out var stems)) {
                        stems = SubscriptionHookFacts.AllocateStems(consumerEntity, consumer.Domain, planEntries);
                        stemsByConsumerEntity[stemKey] = stems;
                    }
                    consumerMethod = "Apply" + stems[planEntry.SubscriptionId] + "Async";
                }
                else {
                    consumerMethod = SubscriptionHookFacts.ConsumerActionMethodName(hook.SubscriptionId);
                }
                entries.Add(new SubscriptionAdapterEntry(
                    hook, producer, consumer, interfaceName, className, consumerMethod,
                    HandlerDependencies(consumer, $"{hook.ConsumerEntityName}Actions")));
            }
        }
        return entries;
    }

    private static string SubscriptionFieldTypeText(
        SubscriptionHookField field,
        DomainEntry producer,
        IReadOnlyDictionary<string, ImportedContract> surfaces) {
        string baseType;
        if (ContractValueShape.IsBuiltInClrType(field.TypeName)) {
            baseType = ContractValueShape.ClrTypeName(field.TypeName);
        }
        else if (surfaces.Values.FirstOrDefault(surface =>
                     string.Equals(surface.Name, producer.Domain.Name, StringComparison.Ordinal)
                     || string.Equals(surface.SourceIdentifier, producer.Domain.Name, StringComparison.Ordinal))
                 is { } ownSurface
                 && (ownSurface.Enums.Any(candidate => string.Equals(candidate.Name, field.TypeName, StringComparison.Ordinal))
                     || ownSurface.Types.Any(candidate => string.Equals(candidate.Name, field.TypeName, StringComparison.Ordinal))
                     || ownSurface.EntityKeys.Any(candidate => string.Equals(candidate.ReferenceTypeName, field.TypeName, StringComparison.Ordinal)))) {
            baseType = $"global::Poly.Generated.{Escape(OwnerNamespace(ownSurface.Name))}.{Escape(field.TypeName)}";
        }
        else if (producer.Domain.Types.OfType<EnumType>().Any(candidate =>
                     string.Equals(candidate.Name, field.TypeName, StringComparison.Ordinal))
                 || producer.Domain.Types.OfType<Poly.DomainModeling.Ontology.ValueType>().Any(candidate =>
                     string.Equals(candidate.Name, field.TypeName, StringComparison.Ordinal))) {
            baseType = $"global::{Escape(CSharpEmit.CSharpNamespace(producer.Domain))}.{Escape(field.TypeName)}";
        }
        else {
            var contract = producer.Domain.ImportedContracts.FirstOrDefault(candidate =>
                candidate.Enums.Any(enumType => string.Equals(enumType.Name, field.TypeName, StringComparison.Ordinal))
                || candidate.Types.Any(type => string.Equals(type.Name, field.TypeName, StringComparison.Ordinal)));
            baseType = contract is not null
                ? $"global::Poly.Generated.{Escape(OwnerNamespace(contract.Name))}.{Escape(field.TypeName)}"
                : ContractValueShape.ClrTypeName(field.TypeName);
        }
        return field.IsOptional ? baseType + "?" : baseType;
    }

    private static void EmitSubscriptionAdapter(
        StringBuilder sb,
        SubscriptionAdapterEntry entry,
        IReadOnlyDictionary<string, ImportedContract> surfaces) {
        var hook = entry.Hook;
        var producerNamespace = $"global::{Escape(CSharpEmit.CSharpNamespace(entry.Producer.Domain))}";
        var consumerNamespace = $"global::{Escape(CSharpEmit.CSharpNamespace(entry.Consumer.Domain))}";
        var interfaceType = $"{producerNamespace}.{Escape(entry.InterfaceName)}";
        var dbContextType = $"{consumerNamespace}.{Escape(entry.Consumer.Domain.Name)}DbContext";
        var actionsType = $"{consumerNamespace}.{Escape(hook.ConsumerEntityName)}Actions";
        var path = $"{hook.ConsumerEntityName}.{hook.RelationshipName}";
        var consumerMethod = entry.ConsumerMethodName;
        var fieldTypes = hook.CarriedFields.Select(field => SubscriptionFieldTypeText(field, entry.Producer, surfaces)).ToList();
        var selfDependency = entry.Dependencies
            .Where(dep => string.Equals(dep.CSharpType, interfaceType, StringComparison.Ordinal))
            .Select(dep => dep.ParameterName)
            .ToHashSet(StringComparer.Ordinal);
        var externalDeps = entry.Dependencies
            .Where(dep => !selfDependency.Contains(dep.ParameterName))
            .ToList();
        string Parameters(bool includeCt) {
            var parts = new List<string> { "string aggregateId", "long version" };
            for (var index = 0; index < fieldTypes.Count; index++)
                parts.Add($"{fieldTypes[index]} {SubscriptionHookFacts.CarriedParameterName(index)}");
            if (includeCt)
                parts.Add("global::System.Threading.CancellationToken ct = default");
            return string.Join(", ", parts);
        }
        string DepDeclaration(HandlerDependency dep) =>
            $"{dep.CSharpType}{(dep.IsOptional ? "?" : "")} {Escape(dep.ParameterName)}{(dep.IsOptional ? " = null" : "")}";
        string DepArgument(HandlerDependency dep) =>
            $"{Escape(dep.ParameterName)}: {Escape(dep.ParameterName)}";
        var extraParameters = externalDeps.Count == 0
            ? ""
            : ", " + string.Join(", ", externalDeps.Select(DepDeclaration));
        var extraArguments = externalDeps.Count == 0
            ? ""
            : ", " + string.Join(", ", externalDeps.Select(DepArgument));
        var actionArguments = new List<string> { "db" };
        foreach (var dep in entry.Dependencies) {
            actionArguments.Add(selfDependency.Contains(dep.ParameterName)
                ? $"{Escape(dep.ParameterName)}: this"
                : $"{Escape(dep.ParameterName)}: {FieldName(dep.ParameterName)}");
        }
        sb.AppendLine($"public sealed class {entry.ClassName} : {interfaceType}");
        sb.AppendLine("{");
        sb.AppendLine($"    private readonly Func<{dbContextType}> _dbContextFactory;");
        foreach (var dep in externalDeps)
            sb.AppendLine($"    private readonly {dep.CSharpType}{(dep.IsOptional ? "?" : "")} {FieldName(dep.ParameterName)};");
        sb.AppendLine();
        sb.AppendLine($"    public {entry.ClassName}(Func<{dbContextType}> dbContextFactory{extraParameters})");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(dbContextFactory);");
        foreach (var dep in externalDeps.Where(dep => !dep.IsOptional))
            sb.AppendLine($"        ArgumentNullException.ThrowIfNull({Escape(dep.ParameterName)});");
        sb.AppendLine("        _dbContextFactory = dbContextFactory;");
        foreach (var dep in externalDeps)
            sb.AppendLine($"        {FieldName(dep.ParameterName)} = {Escape(dep.ParameterName)};");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    public {entry.ClassName}(global::Microsoft.EntityFrameworkCore.DbContextOptions<{dbContextType}> options{extraParameters})");
        sb.AppendLine($"        : this(() => new {dbContextType}(options){extraArguments})");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(options);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    public async global::System.Threading.Tasks.Task<DomainResult> HandleAsync({Parameters(includeCt: true)})");
        sb.AppendLine("    {");
        sb.AppendLine("        if (Poly.Runtime.WorkspaceTransactionScope.CurrentTransaction is null)");
        sb.AppendLine($"            return DomainResult.Failure(DomainFailure.Constraint(\"Subscription '{EscapeString(hook.SubscriptionId)}' requires the producer's ambient transaction; producer must run in its transaction so the subscription can commit atomically.\", \"{EscapeString(path)}\"));");
        sb.AppendLine("        await global::System.Threading.Tasks.Task.Yield();");
        sb.AppendLine($"        var db = Poly.Runtime.WorkspaceDbContextScope.TryGet<{dbContextType}>();");
        sb.AppendLine("        var ownsDb = db is null;");
        sb.AppendLine("        if (db is null)");
        sb.AppendLine("        {");
        sb.AppendLine("            var flushFailure = await PolyRuntimeStorage.FlushAmbientContextsAsync(ct).ConfigureAwait(false);");
        sb.AppendLine("            if (flushFailure is not null)");
        sb.AppendLine("                return DomainResult.Failure(flushFailure);");
        sb.AppendLine($"            db = _dbContextFactory();");
        sb.AppendLine("        }");
        sb.AppendLine("        using var contextScope = Poly.Runtime.WorkspaceDbContextScope.Enter(db);");
        sb.AppendLine("        using var subscriptionGroup = Poly.Runtime.WorkspaceSubscriptionGroup.Enter();");
        sb.AppendLine("        try");
        sb.AppendLine("        {");
        sb.AppendLine($"            var transactionFailure = PolyRuntimeStorage.RequireAmbientTransaction(db, \"{EscapeString(path)}\");");
        sb.AppendLine("            if (transactionFailure is not null)");
        sb.AppendLine($"                return DomainResult.Failure(DomainFailure.Constraint(\"Subscription '{EscapeString(hook.SubscriptionId)}' cannot commit atomically with producer domain '{EscapeString(hook.ProducerDomainName)}': it could not join the producer's ambient transaction.\", \"{EscapeString(path)}\"));");
        sb.AppendLine($"            var actions = new {actionsType}({string.Join(", ", actionArguments)});");
        sb.AppendLine($"            return await actions.{consumerMethod}(aggregateId, version{(hook.CarriedFields.Count == 0 ? "" : ", " + string.Join(", ", hook.CarriedFields.Select((_, index) => SubscriptionHookFacts.CarriedParameterName(index))))}, ct, checkTracked: !ownsDb).ConfigureAwait(false);");
        sb.AppendLine("        }");
        sb.AppendLine("        finally");
        sb.AppendLine("        {");
        sb.AppendLine("            if (ownsDb)");
        sb.AppendLine("                db.Dispose();");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static void EmitBoundarySubscriptionAdapter(
        StringBuilder sb,
        SubscriptionAdapterEntry entry,
        IReadOnlyDictionary<string, ImportedContract> surfaces) {
        var hook = entry.Hook;
        var producerNamespace = $"global::{Escape(CSharpEmit.CSharpNamespace(entry.Producer.Domain))}";
        var consumerNamespace = $"global::{Escape(CSharpEmit.CSharpNamespace(entry.Consumer.Domain))}";
        var interfaceType = $"{producerNamespace}.{Escape(entry.InterfaceName)}";
        var producerDbContextType = $"{producerNamespace}.{Escape(entry.Producer.Domain.Name)}DbContext";
        var consumerDbContextType = $"{consumerNamespace}.{Escape(entry.Consumer.Domain.Name)}DbContext";
        var outboxType = $"{producerNamespace}.{Escape(SubscriptionOutboxFacts.EntityName)}";
        var actionsType = $"{consumerNamespace}.{Escape(hook.ConsumerEntityName)}Actions";
        var path = $"{hook.ConsumerEntityName}.{hook.RelationshipName}";
        var consumerMethod = entry.ConsumerMethodName;
        var fieldTypes = hook.CarriedFields.Select(field => SubscriptionFieldTypeText(field, entry.Producer, surfaces)).ToList();
        var selfDependency = entry.Dependencies
            .Where(dep => string.Equals(dep.CSharpType, interfaceType, StringComparison.Ordinal))
            .Select(dep => dep.ParameterName)
            .ToHashSet(StringComparer.Ordinal);
        var externalDeps = entry.Dependencies
            .Where(dep => !selfDependency.Contains(dep.ParameterName))
            .ToList();

        string Parameters(bool includeCt) {
            var parts = new List<string> { "string aggregateId", "long version" };
            for (var index = 0; index < fieldTypes.Count; index++)
                parts.Add($"{fieldTypes[index]} {SubscriptionHookFacts.CarriedParameterName(index)}");
            if (includeCt)
                parts.Add("global::System.Threading.CancellationToken ct = default");
            return string.Join(", ", parts);
        }
        string DepDeclaration(HandlerDependency dep) =>
            $"{dep.CSharpType}{(dep.IsOptional ? "?" : "")} {Escape(dep.ParameterName)}{(dep.IsOptional ? " = null" : "")}";
        string ExtraParameters() => externalDeps.Count == 0
            ? ""
            : ", " + string.Join(", ", externalDeps.Select(DepDeclaration));
        string ExtraArguments() => externalDeps.Count == 0
            ? ""
            : ", " + string.Join(", ", externalDeps.Select(dep =>
                $"{Escape(dep.ParameterName)}: {Escape(dep.ParameterName)}"));
        var actionArguments = new List<string> { "consumerDb" };
        foreach (var dep in entry.Dependencies) {
            actionArguments.Add(selfDependency.Contains(dep.ParameterName)
                ? $"{Escape(dep.ParameterName)}: this"
                : $"{Escape(dep.ParameterName)}: {FieldName(dep.ParameterName)}");
        }
        var consumerArguments = string.Join(", ", actionArguments);
        var stageLiteral = hook.ConsumerStageName is null
            ? "null"
            : $"\"{EscapeString(hook.ConsumerStageName)}\"";
        var producerDomainId = EscapeString(hook.ProducerDomainName.ToLowerInvariant());
        var subscriptionId = EscapeString(hook.SubscriptionId);
        var idempotencyKey = $"KeyCodec.Canonical(\"{producerDomainId}\", \"{subscriptionId}\", \"{EscapeString(hook.ProducerEntityName)}\", aggregateId, version)";
        var carriedArgumentList = hook.CarriedFields.Count == 0
            ? $"row.ProducerKey, row.ProducerVersion, ct, checkTracked: false"
            : $"row.ProducerKey, row.ProducerVersion, " + string.Join(", ",
                Enumerable.Range(0, hook.CarriedFields.Count).Select(index => $"payload.{Escape(hook.CarriedFields[index].Name)}")) + ", ct, checkTracked: false";

        sb.AppendLine($"public sealed class {entry.ClassName} : {interfaceType}, ISubscriptionOutboxChannel");
        sb.AppendLine("{");
        sb.AppendLine($"    private readonly Func<{producerDbContextType}> _producerDbContextFactory;");
        sb.AppendLine($"    private readonly Func<{consumerDbContextType}> _consumerDbContextFactory;");
        foreach (var dep in externalDeps)
            sb.AppendLine($"    private readonly {dep.CSharpType}{(dep.IsOptional ? "?" : "")} {FieldName(dep.ParameterName)};");
        sb.AppendLine();
        if (hook.CarriedFields.Count > 0) {
            sb.AppendLine("    private sealed class SubscriptionOutboxPayload");
            sb.AppendLine("    {");
            for (var index = 0; index < hook.CarriedFields.Count; index++) {
                var field = hook.CarriedFields[index];
                var initializer = field.IsOptional
                    ? ""
                    : fieldTypes[index] == "string" ? " = \"\";" : " = default!;";
                sb.AppendLine($"        public {fieldTypes[index]} {Escape(field.Name)} {{ get; set; }}{initializer}");
            }
            sb.AppendLine("    }");
            sb.AppendLine();
        }
        sb.AppendLine($"    public {entry.ClassName}(");
        sb.AppendLine($"        Func<{producerDbContextType}> producerDbContextFactory,");
        sb.AppendLine($"        Func<{consumerDbContextType}> consumerDbContextFactory{ExtraParameters()})");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(producerDbContextFactory);");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(consumerDbContextFactory);");
        foreach (var dep in externalDeps.Where(dep => !dep.IsOptional))
            sb.AppendLine($"        ArgumentNullException.ThrowIfNull({Escape(dep.ParameterName)});");
        sb.AppendLine("        _producerDbContextFactory = producerDbContextFactory;");
        sb.AppendLine("        _consumerDbContextFactory = consumerDbContextFactory;");
        foreach (var dep in externalDeps)
            sb.AppendLine($"        {FieldName(dep.ParameterName)} = {Escape(dep.ParameterName)};");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    public {entry.ClassName}(DbContextOptions<{producerDbContextType}> producerOptions, DbContextOptions<{consumerDbContextType}> consumerOptions{ExtraParameters()})");
        sb.AppendLine($"        : this(() => new {producerDbContextType}(producerOptions), () => new {consumerDbContextType}(consumerOptions){ExtraArguments()})");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(producerOptions);");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(consumerOptions);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    public Task<DomainResult> HandleAsync({Parameters(includeCt: true)})");
        sb.AppendLine("    {");
        sb.AppendLine("        ct.ThrowIfCancellationRequested();");
        sb.AppendLine("        if (WorkspaceTransactionScope.CurrentTransaction is null)");
        sb.AppendLine($"            return Task.FromResult(DomainResult.Failure(DomainFailure.Constraint(\"Subscription '{subscriptionId}' requires the producer's ambient transaction so its outbox row commits with the producer change.\", \"{EscapeString(path)}\")));");
        sb.AppendLine($"        var producerDb = WorkspaceDbContextScope.TryGet<{producerDbContextType}>();");
        sb.AppendLine("        if (producerDb is null)");
        sb.AppendLine($"            return Task.FromResult(DomainResult.Failure(DomainFailure.Constraint(\"Subscription '{subscriptionId}' could not find the active producer DbContext for domain '{EscapeString(hook.ProducerDomainName)}'; the outbox hook never splits the producer's transaction.\", \"{EscapeString(path)}\")));");
        sb.AppendLine($"        var row = new {outboxType}");
        sb.AppendLine("        {");
        sb.AppendLine($"            SubscriptionId = \"{subscriptionId}\",");
        sb.AppendLine($"            ConsumerDomain = \"{EscapeString(hook.ConsumerDomainName)}\",");
        sb.AppendLine($"            ConsumerEntity = \"{EscapeString(hook.ConsumerEntityName)}\",");
        sb.AppendLine($"            ConsumerStage = {stageLiteral},");
        sb.AppendLine($"            RelationshipName = \"{EscapeString(hook.RelationshipName)}\",");
        sb.AppendLine($"            ProducerEntity = \"{EscapeString(hook.ProducerEntityName)}\",");
        sb.AppendLine("            ProducerKey = aggregateId,");
        sb.AppendLine("            ProducerVersion = version,");
        sb.AppendLine($"            IdempotencyKey = {idempotencyKey},");
        if (hook.CarriedFields.Count == 0) {
            sb.AppendLine("            CarriedFieldsJson = \"{}\",");
        }
        else {
            sb.AppendLine("            CarriedFieldsJson = JsonSerializer.Serialize(new SubscriptionOutboxPayload");
            sb.AppendLine("            {");
            for (var index = 0; index < hook.CarriedFields.Count; index++)
                sb.AppendLine($"                {Escape(hook.CarriedFields[index].Name)} = {SubscriptionHookFacts.CarriedParameterName(index)},");
            sb.AppendLine("            }),");
        }
        sb.AppendLine("            Hop = WorkspaceOutboxHopScope.CurrentHop + 1,");
        sb.AppendLine("            Delivered = false,");
        sb.AppendLine("            DeadLettered = false,");
        sb.AppendLine("            Attempts = 0,");
        sb.AppendLine("            LastError = null,");
        sb.AppendLine("        };");
        sb.AppendLine("        producerDb.SubscriptionOutbox.Add(row);");
        sb.AppendLine("        return Task.FromResult(DomainResult.Success());");
        sb.AppendLine("    }");
        sb.AppendLine();
        var producerEntityLiteral = EscapeString(hook.ProducerEntityName);
        var inboxType = $"{consumerNamespace}.{Escape(SubscriptionOutboxFacts.InboxEntityName)}";
        sb.AppendLine("    private static readonly HashSet<string> NoSkippedIdempotencyKeys = new(StringComparer.Ordinal);");
        sb.AppendLine();
        sb.AppendLine("    public Task<IReadOnlyList<SubscriptionOutboxDelivery>> DrainAsync(CancellationToken ct = default) =>");
        sb.AppendLine("        DrainAsync(NoSkippedIdempotencyKeys, ct);");
        sb.AppendLine();
        sb.AppendLine("    public async Task<IReadOnlyList<SubscriptionOutboxDelivery>> DrainAsync(IReadOnlySet<string> skipIdempotencyKeys, CancellationToken ct = default)");
        sb.AppendLine("    {");
        sb.AppendLine($"        using var activity = PolyRuntimeTracing.StartOutboxDrain(\"{EscapeString(hook.ProducerDomainName)}\", \"{producerEntityLiteral}\", \"{subscriptionId}\", ct);");
        var drainBody = new StringBuilder();
        drainBody.AppendLine("        ArgumentNullException.ThrowIfNull(skipIdempotencyKeys);");
        drainBody.AppendLine("        var blockedProducerKeys = new HashSet<string>(StringComparer.Ordinal);");
        drainBody.AppendLine("        var deliveries = new List<SubscriptionOutboxDelivery>();");
        drainBody.AppendLine("        using var producerDb = _producerDbContextFactory();");
        drainBody.AppendLine("        if (skipIdempotencyKeys.Count > 0)");
        drainBody.AppendLine("        {");
        drainBody.AppendLine("            var skipList = skipIdempotencyKeys.ToList();");
        drainBody.AppendLine("            var skippedKeys = await producerDb.SubscriptionOutbox");
        drainBody.AppendLine($"                .Where(row => row.SubscriptionId == \"{subscriptionId}\" && row.ProducerEntity == \"{producerEntityLiteral}\" && skipList.Contains(row.IdempotencyKey))");
        drainBody.AppendLine("                .Select(row => row.ProducerKey)");
        drainBody.AppendLine("                .ToListAsync(ct)");
        drainBody.AppendLine("                .ConfigureAwait(false);");
        drainBody.AppendLine("            foreach (var skippedKey in skippedKeys)");
        drainBody.AppendLine("                blockedProducerKeys.Add(skippedKey);");
        drainBody.AppendLine("        }");
        drainBody.AppendLine("        var attempted = 0;");
        drainBody.AppendLine($"        while (attempted < {SubscriptionOutboxFacts.DrainBatchSize})");
        drainBody.AppendLine("        {");
        drainBody.AppendLine("            var blocked = blockedProducerKeys.ToList();");
        drainBody.AppendLine("            var pending = await producerDb.SubscriptionOutbox");
        drainBody.AppendLine($"                .Where(row => row.SubscriptionId == \"{subscriptionId}\"");
        drainBody.AppendLine($"                    && row.ProducerEntity == \"{producerEntityLiteral}\"");
        drainBody.AppendLine("                    && !row.Delivered");
        drainBody.AppendLine("                    && !row.DeadLettered");
        drainBody.AppendLine("                    && !blocked.Contains(row.ProducerKey)");
        drainBody.AppendLine("                    && !producerDb.SubscriptionOutbox.Any(earlier =>");
        drainBody.AppendLine($"                        earlier.SubscriptionId == \"{subscriptionId}\"");
        drainBody.AppendLine($"                        && earlier.ProducerEntity == \"{producerEntityLiteral}\"");
        drainBody.AppendLine("                        && earlier.ProducerKey == row.ProducerKey");
        drainBody.AppendLine("                        && !earlier.Delivered");
        drainBody.AppendLine("                        && !earlier.DeadLettered");
        drainBody.AppendLine("                        && earlier.ProducerVersion < row.ProducerVersion))");
        drainBody.AppendLine("                .OrderBy(row => row.ProducerKey)");
        drainBody.AppendLine("                .ThenBy(row => row.ProducerVersion)");
        drainBody.AppendLine("                .ThenBy(row => row.IdempotencyKey)");
        drainBody.AppendLine($"                .Take({SubscriptionOutboxFacts.DrainBatchSize} - attempted)");
        drainBody.AppendLine("                .ToListAsync(ct)");
        drainBody.AppendLine("                .ConfigureAwait(false);");
        drainBody.AppendLine("            if (pending.Count == 0)");
        drainBody.AppendLine("                break;");
        drainBody.AppendLine("            // The database collation selects the bounded batch; re-sort ordinals in memory so");
        drainBody.AppendLine("            // delivery order is deterministic across SQLite and SQL Server collations.");
        drainBody.AppendLine("            pending.Sort((left, right) =>");
        drainBody.AppendLine("            {");
        drainBody.AppendLine("                var byKey = string.CompareOrdinal(left.ProducerKey, right.ProducerKey);");
        drainBody.AppendLine("                if (byKey != 0)");
        drainBody.AppendLine("                    return byKey;");
        drainBody.AppendLine("                var byVersion = left.ProducerVersion.CompareTo(right.ProducerVersion);");
        drainBody.AppendLine("                if (byVersion != 0)");
        drainBody.AppendLine("                    return byVersion;");
        drainBody.AppendLine("                return string.CompareOrdinal(left.IdempotencyKey, right.IdempotencyKey);");
        drainBody.AppendLine("            });");
        drainBody.AppendLine("            var madeProgress = false;");
        drainBody.AppendLine("            foreach (var row in pending)");
        drainBody.AppendLine("            {");
        drainBody.AppendLine($"                if (attempted >= {SubscriptionOutboxFacts.DrainBatchSize})");
        drainBody.AppendLine("                    break;");
        drainBody.AppendLine("                if (skipIdempotencyKeys.Contains(row.IdempotencyKey))");
        drainBody.AppendLine("                {");
        drainBody.AppendLine("                    blockedProducerKeys.Add(row.ProducerKey);");
        drainBody.AppendLine("                    madeProgress = true;");
        drainBody.AppendLine("                    continue;");
        drainBody.AppendLine("                }");
        drainBody.AppendLine("                if (blockedProducerKeys.Contains(row.ProducerKey))");
        drainBody.AppendLine("                    continue;");
        drainBody.AppendLine("                attempted++;");
        drainBody.AppendLine("                madeProgress = true;");
        drainBody.AppendLine($"                if (row.Hop > {SubscriptionOutboxFacts.HopLimit})");
        drainBody.AppendLine("                {");
        drainBody.AppendLine("                    row.DeadLettered = true;");
        drainBody.AppendLine($"                    var hopMessage = $\"subscription outbox hop limit {SubscriptionOutboxFacts.HopLimit} exceeded for subscription '{{row.SubscriptionId}}' on producer key '{{row.ProducerKey}}'.\";");
        drainBody.AppendLine("                    row.LastError = hopMessage;");
        drainBody.AppendLine("                    await producerDb.SaveChangesAsync(ct).ConfigureAwait(false);");
        drainBody.AppendLine("                    deliveries.Add(new SubscriptionOutboxDelivery(");
        drainBody.AppendLine("                        row.SubscriptionId,");
        drainBody.AppendLine("                        row.ProducerEntity,");
        drainBody.AppendLine("                        row.ProducerKey,");
        drainBody.AppendLine("                        row.ProducerVersion,");
        drainBody.AppendLine("                        row.ConsumerDomain,");
        drainBody.AppendLine("                        row.ConsumerEntity,");
        drainBody.AppendLine("                        row.Hop,");
        drainBody.AppendLine("                        false,");
        drainBody.AppendLine("                        true,");
        drainBody.AppendLine("                        DomainFailure.Cascade(hopMessage),");
        drainBody.AppendLine("                        hopMessage,");
        drainBody.AppendLine("                        row.IdempotencyKey,");
        drainBody.AppendLine("                        false));");
        drainBody.AppendLine("                    continue;");
        drainBody.AppendLine("                }");
        drainBody.AppendLine("                var result = DomainResult.Success();");
        drainBody.AppendLine("                var alreadyDelivered = false;");
        drainBody.AppendLine("                try");
        drainBody.AppendLine("                {");
        if (hook.CarriedFields.Count > 0)
            drainBody.AppendLine("                    var payload = JsonSerializer.Deserialize<SubscriptionOutboxPayload>(row.CarriedFieldsJson) ?? new SubscriptionOutboxPayload();");
        drainBody.AppendLine("                    using var consumerDb = _consumerDbContextFactory();");
        drainBody.AppendLine("                    alreadyDelivered = await consumerDb.SubscriptionInbox.AsNoTracking().AnyAsync(entry => entry.IdempotencyKey == row.IdempotencyKey, ct).ConfigureAwait(false);");
        drainBody.AppendLine("                    if (!alreadyDelivered)");
        drainBody.AppendLine("                    {");
        drainBody.AppendLine("                        await using var transaction = await consumerDb.Database.BeginTransactionAsync(ct).ConfigureAwait(false);");
        drainBody.AppendLine("                        using var transactionScope = WorkspaceTransactionScope.Enter(transaction.GetDbTransaction());");
        drainBody.AppendLine("                        using var contextScope = WorkspaceDbContextScope.Enter(consumerDb);");
        drainBody.AppendLine("                        using var subscriptionGroup = WorkspaceSubscriptionGroup.Enter();");
        drainBody.AppendLine("                        using var hopScope = WorkspaceOutboxHopScope.Enter(row.Hop);");
        drainBody.AppendLine("                        var settled = false;");
        drainBody.AppendLine("                        try");
        drainBody.AppendLine("                        {");
        drainBody.AppendLine($"                            consumerDb.SubscriptionInbox.Add(new {inboxType}");
        drainBody.AppendLine("                            {");
        drainBody.AppendLine("                                IdempotencyKey = row.IdempotencyKey,");
        drainBody.AppendLine("                                SubscriptionId = row.SubscriptionId,");
        drainBody.AppendLine("                                ProducerEntity = row.ProducerEntity,");
        drainBody.AppendLine("                                ProducerKey = row.ProducerKey,");
        drainBody.AppendLine("                                ProducerVersion = row.ProducerVersion,");
        drainBody.AppendLine("                            });");
        drainBody.AppendLine("                            var duplicateReceipt = false;");
        drainBody.AppendLine("                            try");
        drainBody.AppendLine("                            {");
        drainBody.AppendLine("                                await consumerDb.SaveChangesAsync(ct).ConfigureAwait(false);");
        drainBody.AppendLine("                            }");
        drainBody.AppendLine("                            catch (DbUpdateException)");
        drainBody.AppendLine("                            {");
        drainBody.AppendLine("                                await PolyRuntimeStorage.RollbackQuietlyAsync(transaction).ConfigureAwait(false);");
        drainBody.AppendLine("                                settled = true;");
        drainBody.AppendLine("                                using var verifier = _consumerDbContextFactory();");
        drainBody.AppendLine("                                if (!await verifier.SubscriptionInbox.AsNoTracking().AnyAsync(entry => entry.IdempotencyKey == row.IdempotencyKey, ct).ConfigureAwait(false))");
        drainBody.AppendLine("                                    throw;");
        drainBody.AppendLine("                                duplicateReceipt = true;");
        drainBody.AppendLine("                                alreadyDelivered = true;");
        drainBody.AppendLine("                            }");
        drainBody.AppendLine("                            if (!duplicateReceipt)");
        drainBody.AppendLine("                            {");
        drainBody.AppendLine($"                                var actions = new {actionsType}({consumerArguments});");
        drainBody.AppendLine($"                                result = await actions.{consumerMethod}({carriedArgumentList}).ConfigureAwait(false);");
        drainBody.AppendLine("                                if (result.IsSuccess)");
        drainBody.AppendLine("                                {");
        drainBody.AppendLine("                                    await consumerDb.SaveChangesAsync(ct).ConfigureAwait(false);");
        drainBody.AppendLine("                                    await transaction.CommitAsync(ct).ConfigureAwait(false);");
        drainBody.AppendLine("                                    settled = true;");
        drainBody.AppendLine("                                }");
        drainBody.AppendLine("                                else");
        drainBody.AppendLine("                                {");
        drainBody.AppendLine("                                    await PolyRuntimeStorage.RollbackQuietlyAsync(transaction).ConfigureAwait(false);");
        drainBody.AppendLine("                                    settled = true;");
        drainBody.AppendLine("                                }");
        drainBody.AppendLine("                            }");
        drainBody.AppendLine("                        }");
        drainBody.AppendLine("                        catch");
        drainBody.AppendLine("                        {");
        drainBody.AppendLine("                            if (!settled)");
        drainBody.AppendLine("                                await PolyRuntimeStorage.RollbackQuietlyAsync(transaction).ConfigureAwait(false);");
        drainBody.AppendLine("                            throw;");
        drainBody.AppendLine("                        }");
        drainBody.AppendLine("                    }");
        drainBody.AppendLine("                }");
        drainBody.AppendLine("                catch (OperationCanceledException) when (ct.IsCancellationRequested)");
        drainBody.AppendLine("                {");
        drainBody.AppendLine("                    throw;");
        drainBody.AppendLine("                }");
        drainBody.AppendLine("                catch (Exception ex)");
        drainBody.AppendLine("                {");
        drainBody.AppendLine("                    row.Attempts += 1;");
        drainBody.AppendLine("                    row.LastError = ex.Message;");
        drainBody.AppendLine($"                    if (row.Attempts >= {SubscriptionOutboxFacts.MaxAttempts})");
        drainBody.AppendLine("                    {");
        drainBody.AppendLine("                        row.DeadLettered = true;");
        drainBody.AppendLine($"                        row.LastError = ex.Message + \" (dead-lettered after \" + row.Attempts + \" attempts)\";");
        drainBody.AppendLine("                    }");
        drainBody.AppendLine("                    try");
        drainBody.AppendLine("                    {");
        drainBody.AppendLine("                        await producerDb.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);");
        drainBody.AppendLine("                    }");
        drainBody.AppendLine("                    catch");
        drainBody.AppendLine("                    {");
        drainBody.AppendLine("                    }");
        drainBody.AppendLine("                    throw;");
        drainBody.AppendLine("                }");
        drainBody.AppendLine("                if (result.IsSuccess)");
        drainBody.AppendLine("                {");
        drainBody.AppendLine("                    row.Delivered = true;");
        drainBody.AppendLine("                    row.LastError = null;");
        drainBody.AppendLine("                    await producerDb.SaveChangesAsync(ct).ConfigureAwait(false);");
        drainBody.AppendLine("                    deliveries.Add(new SubscriptionOutboxDelivery(");
        drainBody.AppendLine("                        row.SubscriptionId,");
        drainBody.AppendLine("                        row.ProducerEntity,");
        drainBody.AppendLine("                        row.ProducerKey,");
        drainBody.AppendLine("                        row.ProducerVersion,");
        drainBody.AppendLine("                        row.ConsumerDomain,");
        drainBody.AppendLine("                        row.ConsumerEntity,");
        drainBody.AppendLine("                        row.Hop,");
        drainBody.AppendLine("                        true,");
        drainBody.AppendLine("                        false,");
        drainBody.AppendLine("                        null,");
        drainBody.AppendLine("                        null,");
        drainBody.AppendLine("                        row.IdempotencyKey,");
        drainBody.AppendLine("                        alreadyDelivered));");
        drainBody.AppendLine("                }");
        drainBody.AppendLine("                else");
        drainBody.AppendLine("                {");
        drainBody.AppendLine("                    row.Attempts += 1;");
        drainBody.AppendLine("                    row.LastError = result.ErrorMessage ?? result.Error?.Message ?? \"Subscription delivery failed.\";");
        drainBody.AppendLine($"                    var deadLettered = row.Attempts >= {SubscriptionOutboxFacts.MaxAttempts};");
        drainBody.AppendLine("                    if (deadLettered)");
        drainBody.AppendLine("                    {");
        drainBody.AppendLine("                        row.DeadLettered = true;");
        drainBody.AppendLine("                        row.LastError = row.LastError + \" (dead-lettered after \" + row.Attempts + \" attempts)\";");
        drainBody.AppendLine("                    }");
        drainBody.AppendLine("                    await producerDb.SaveChangesAsync(ct).ConfigureAwait(false);");
        drainBody.AppendLine("                    deliveries.Add(new SubscriptionOutboxDelivery(");
        drainBody.AppendLine("                        row.SubscriptionId,");
        drainBody.AppendLine("                        row.ProducerEntity,");
        drainBody.AppendLine("                        row.ProducerKey,");
        drainBody.AppendLine("                        row.ProducerVersion,");
        drainBody.AppendLine("                        row.ConsumerDomain,");
        drainBody.AppendLine("                        row.ConsumerEntity,");
        drainBody.AppendLine("                        row.Hop,");
        drainBody.AppendLine("                        false,");
        drainBody.AppendLine("                        deadLettered,");
        drainBody.AppendLine("                        deadLettered ? DomainFailure.Cascade(row.LastError) : result.Error,");
        drainBody.AppendLine("                        row.LastError,");
        drainBody.AppendLine("                        row.IdempotencyKey,");
        drainBody.AppendLine("                        false));");
        drainBody.AppendLine("                    if (!deadLettered)");
        drainBody.AppendLine("                        blockedProducerKeys.Add(row.ProducerKey);");
        drainBody.AppendLine("                }");
        drainBody.AppendLine("            }");
        drainBody.AppendLine("            if (!madeProgress)");
        drainBody.AppendLine("                break;");
        drainBody.AppendLine("        }");
        drainBody.AppendLine("        if (activity.Activity is not null)");
        drainBody.AppendLine("        {");
        drainBody.AppendLine("            var failedDelivery = deliveries.FirstOrDefault(delivery => !delivery.Succeeded);");
        drainBody.AppendLine("            activity.CompleteOutcome(failedDelivery is null ? null : failedDelivery.Failure?.Kind.ToString() ?? \"failure\");");
        drainBody.AppendLine("        }");
        drainBody.AppendLine("        return deliveries;");
        foreach (var line in drainBody.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries))
            sb.AppendLine(line.TrimEnd('\r'));
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static string FieldName(string parameterName) => "_" + Escape(parameterName).TrimStart('@');

    private static void EmitHostIntegration(
        StringBuilder sb,
        IReadOnlyList<DomainEntry> domains,
        IReadOnlyDictionary<string, ImportedContract> surfaces,
        IReadOnlyList<AccessAdapterEntry> accessAdapters,
        IReadOnlyList<SubscriptionAdapterEntry> subscriptionAdapters,
        bool includeCrossDomainReadCache) {
        var hasBoundaryAdapters = subscriptionAdapters.Any(adapter => adapter.Hook.IsBoundary);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        if (hasBoundaryAdapters)
            sb.AppendLine("using System.Collections.Generic;");
        if (accessAdapters.Any(adapter => adapter.Surface.Fields.Any(field =>
                adapter.ReferencedMethods.Contains(CrossDomainPorts.FieldMethodName(field.Name))
                && ContractValueShape.IsContractOwnedType(adapter.OwnerSurface, field.TypeName))) || hasBoundaryAdapters)
            sb.AppendLine("using System.Linq;");
        if (hasBoundaryAdapters)
            sb.AppendLine("using System.Text.Json;");
        if (accessAdapters.Count > 0 || subscriptionAdapters.Count > 0)
            sb.AppendLine("using System.Threading;");
        if (accessAdapters.Count > 0 || subscriptionAdapters.Count > 0)
            sb.AppendLine("using System.Threading.Tasks;");
        if (accessAdapters.Count > 0 || subscriptionAdapters.Count > 0)
            sb.AppendLine("using Microsoft.EntityFrameworkCore;");
        if (hasBoundaryAdapters)
            sb.AppendLine("using Microsoft.EntityFrameworkCore.Storage;");
        sb.AppendLine("using Poly.Runtime;");
        sb.AppendLine("using Poly.Generated.Contracts;");
        sb.AppendLine();
        sb.AppendLine("namespace Poly.Generated.Host;");
        sb.AppendLine();
        EmitContractResultsHelper(sb);
        sb.AppendLine();

        if (hasBoundaryAdapters) {
            EmitOutboxDeliveryTypes(sb);
            sb.AppendLine();
        }

        foreach (var adapter in accessAdapters)
            EmitAccessAdapter(sb, adapter, includeCrossDomainReadCache);

        foreach (var adapter in subscriptionAdapters) {
            if (adapter.Hook.IsBoundary)
                EmitBoundarySubscriptionAdapter(sb, adapter, surfaces);
            else
                EmitSubscriptionAdapter(sb, adapter, surfaces);
        }
    }

    private static void EmitOutboxDeliveryTypes(StringBuilder sb) {
        sb.AppendLine("public sealed record SubscriptionOutboxDelivery(");
        sb.AppendLine("    string SubscriptionId,");
        sb.AppendLine("    string ProducerEntity,");
        sb.AppendLine("    string ProducerKey,");
        sb.AppendLine("    long ProducerVersion,");
        sb.AppendLine("    string ConsumerDomain,");
        sb.AppendLine("    string ConsumerEntity,");
        sb.AppendLine("    int Hop,");
        sb.AppendLine("    bool Succeeded,");
        sb.AppendLine("    bool DeadLettered,");
        sb.AppendLine("    DomainFailure? Failure,");
        sb.AppendLine("    string? Message,");
        sb.AppendLine("    string IdempotencyKey = \"\",");
        sb.AppendLine("    bool AlreadyDelivered = false);");
        sb.AppendLine();
        sb.AppendLine("public interface ISubscriptionOutboxChannel");
        sb.AppendLine("{");
        sb.AppendLine("    Task<IReadOnlyList<SubscriptionOutboxDelivery>> DrainAsync(CancellationToken ct = default);");
        sb.AppendLine("    Task<IReadOnlyList<SubscriptionOutboxDelivery>> DrainAsync(IReadOnlySet<string> skipIdempotencyKeys, CancellationToken ct = default);");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("public static class WorkspaceSubscriptionOutbox");
        sb.AppendLine("{");
        sb.AppendLine("    public static async Task<IReadOnlyList<SubscriptionOutboxDelivery>> DrainAsync(");
        sb.AppendLine("        IEnumerable<ISubscriptionOutboxChannel> channels,");
        sb.AppendLine("        CancellationToken ct = default)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(channels);");
        sb.AppendLine("        var list = new List<ISubscriptionOutboxChannel>(channels);");
        sb.AppendLine("        var deliveries = new List<SubscriptionOutboxDelivery>();");
        sb.AppendLine("        var skippedIdempotencyKeys = new HashSet<string>(StringComparer.Ordinal);");
        sb.AppendLine("        while (true)");
        sb.AppendLine("        {");
        sb.AppendLine("            var progressed = false;");
        sb.AppendLine("            foreach (var channel in list)");
        sb.AppendLine("            {");
        sb.AppendLine("                var batch = await channel.DrainAsync(skippedIdempotencyKeys, ct).ConfigureAwait(false);");
        sb.AppendLine("                deliveries.AddRange(batch);");
        sb.AppendLine("                foreach (var delivery in batch)");
        sb.AppendLine("                {");
        sb.AppendLine("                    if (delivery.Succeeded || delivery.DeadLettered)");
        sb.AppendLine("                        progressed = true;");
        sb.AppendLine("                    else");
        sb.AppendLine("                        skippedIdempotencyKeys.Add(delivery.IdempotencyKey);");
        sb.AppendLine("                }");
        sb.AppendLine("            }");
        sb.AppendLine("            if (!progressed)");
        sb.AppendLine("                break;");
        sb.AppendLine("        }");
        sb.AppendLine("        return deliveries;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
    }

    private static string EscapeString(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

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
        sb.AppendLine("            result.Error?.Guard,");
        sb.AppendLine("            result.Error?.Code);");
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
        sb.AppendLine("            result.Error?.Guard,");
        sb.AppendLine("            result.Error?.Code);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static DomainResult ToDomainResult(ContractCallResult result)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(result);");
        sb.AppendLine("        if (result.Succeeded)");
        sb.AppendLine("            return DomainResult.Success();");
        sb.AppendLine("        return DomainResult.Failure(");
        sb.AppendLine("            ToDomainFailure(result.ErrorMessage, result.ErrorKind, result.ElementPath, result.Guard, result.ErrorCode));");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static DomainResult<T> ToDomainResult<T>(ContractCallResult<T> result)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(result);");
        sb.AppendLine("        if (result.Succeeded)");
        sb.AppendLine("            return DomainResult<T>.Success(result.Value!);");
        sb.AppendLine("        return DomainResult<T>.Failure(");
        sb.AppendLine("            ToDomainFailure(result.ErrorMessage, result.ErrorKind, result.ElementPath, result.Guard, result.ErrorCode));");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    private static DomainFailure ToDomainFailure(");
        sb.AppendLine("        string? message, DomainFailureKind? kind, string? elementPath, string? guard, string? errorCode)");
        sb.AppendLine("    {");
        sb.AppendLine("        var text = message ?? \"Contract operation failed.\";");
        sb.AppendLine("        return kind switch");
        sb.AppendLine("        {");
        foreach (var kind in Enum.GetValues<Poly.DomainModeling.Lowering.FailureKind>()) {
            var name = kind.ToString();
            sb.AppendLine($"            DomainFailureKind.{name} => DomainFailure.{name}(text, elementPath, guard, errorCode),");
        }
        sb.AppendLine("            _ => DomainFailure.Constraint(text, elementPath, guard, errorCode),");
        sb.AppendLine("        };");
        sb.AppendLine("    }");
        sb.AppendLine("}");
    }

    private static string MapType(string typeName) =>
        ContractValueShape.IsBuiltInClrType(typeName)
            ? ContractValueShape.ClrTypeName(typeName)
            : Escape(ContractValueShape.ClrTypeName(typeName));

    private static string OwnerNamespace(string name) =>
        name.Length == 0 ? "Unknown" : name;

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

    private sealed record DomainEntry(
        Domain Domain, bool HasHandlers = false, AnalysisResult? Analysis = null,
        bool HasDbContext = false, ArtifactCatalog? Catalog = null,
        IReadOnlyList<SubscriptionHook>? SubscriptionHooks = null);
}