using Poly.AbstractSyntax.Analysis;
using Poly.Diagnostics;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Extensions.CSharp;
using Poly.Extensions.Dsl;

namespace Poly.Compilation;

/// <summary>One .poly source in a directory workspace: its path and its text.</summary>
public sealed record WorkspaceDocument(string File, string Text);

/// <summary>
/// The outcome of compiling a directory workspace. <see cref="Documents"/> has one result per
/// input document, in input order, including documents refused before compilation by the
/// workspace graph checks (duplicate domain names, cycles, colliding sibling ids, unknown uses).
/// </summary>
public sealed record WorkspaceCompileResult(IReadOnlyList<CompileResult> Documents) {
    public bool Succeeded => Documents.All(document => document.Succeeded);
    public IReadOnlyList<CompileDiagnostic> Diagnostics =>
        [.. Documents.SelectMany(document => document.Diagnostics)];
}

/// <summary>
/// Compiles a directory workspace: a set of <c>.poly</c> documents with unique domain names.
/// Each document's sibling domain id is the lower-case domain name; <c>uses &lt;id&gt;</c>
/// resolves a sibling before the library catalog. The workspace builds the sibling graph, refuses
/// duplicate names, cycles, colliding library ids and unknown ids, then compiles each domain once
/// in topological order. A compiled dependency's surface is produced by the existing
/// <see cref="InternalDomainProducer"/> and registered as an ordinary surface-only
/// <see cref="ContractContribution"/> in a workspace catalog overlay, so consumers seed it through
/// the same <c>ImportedContract</c> / pin / fingerprint analysis path a library uses.
/// </summary>
public sealed class WorkspaceCompiler {
    private readonly LibraryCatalog _catalog;
    private readonly SessionOptions _options;
    private readonly IFrontEnd _frontEnd;
    private readonly InternalDomainProducer _producer = new();
    private readonly object _gate = new();

    public WorkspaceCompiler(LibraryCatalog catalog, SessionOptions options, IFrontEnd? frontEnd = null) {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(options);
        if (!ReferenceEquals(catalog, options.Catalog))
            throw new ArgumentException(
                "The catalog must be the one the session options resolve against.", nameof(catalog));
        _frontEnd = frontEnd ?? DslFrontEnd.Instance;
        _options = options with {
            Authoring = true,
            WorkspaceDomainApi = true,
            TargetTypeSystem = options.TargetTypeSystem ?? CSharpTypeSystem.Shared,
        };
        _catalog = catalog;
    }

    /// <summary>Compiles every document and produces artifacts, like <see cref="PolyCompiler.Compile"/>.</summary>
    public WorkspaceCompileResult Compile(
        IReadOnlyList<WorkspaceDocument> documents, string? target = null, CancellationToken cancel = default) {
        ArgumentNullException.ThrowIfNull(documents);
        lock (_gate)
            return ExecutionStack.RunOnParseStack(() => Run(documents, produce: true, target, cancel));
    }

    /// <summary>Analyzes every document without lowering or producing, like <see cref="PolyCompiler.Analyze"/>.</summary>
    public WorkspaceCompileResult Analyze(
        IReadOnlyList<WorkspaceDocument> documents, string? target = null, CancellationToken cancel = default) {
        ArgumentNullException.ThrowIfNull(documents);
        lock (_gate)
            return ExecutionStack.RunOnParseStack(() => Run(documents, produce: false, target, cancel));
    }

    private WorkspaceCompileResult Run(
        IReadOnlyList<WorkspaceDocument> documents, bool produce, string? target, CancellationToken cancel) {
        if (_catalog.TargetError(target) is { } targetError)
            return TargetFailure(documents, targetError);

        var nodes = documents.Select((document, index) => new Node(index, document)).ToList();
        foreach (var node in nodes) {
            cancel.ThrowIfCancellationRequested();
            var parsed = _frontEnd.ParseHeader(node.Source.Text);
            node.ParsedHeader = parsed;
            if (parsed is FrontEndDocument header && header.Name.Length > 0) {
                node.Header = header;
                node.DomainId = header.Name.ToLowerInvariant();
            }
        }

        var docsById = nodes
            .Where(node => node.DomainId is not null)
            .GroupBy(node => node.DomainId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        ValidateDuplicates(docsById);
        ValidateLibraryCollisions(nodes);
        ValidateUses(nodes, docsById);
        ValidateCycles(nodes, docsById);
        PropagateInvalidDependencies(nodes, docsById);
        var usedSiblingIds = nodes
            .Where(node => node.Header is not null && !node.Invalid)
            .SelectMany(node => node.SiblingUses)
            .ToHashSet(StringComparer.Ordinal);

        var results = new CompileResult?[documents.Count];
        foreach (var node in nodes) {
            cancel.ThrowIfCancellationRequested();
            if (node.Header is null) {
                // A header that did not parse belongs to no workspace graph; the compiler reports
                // its exact parse/empty-document diagnostic unchanged.
                var compiler = new PolyCompiler(_catalog, _options, _frontEnd);
                results[node.Index] = produce
                    ? compiler.CompileParsed(node.ParsedHeader!.Value, node.Source.Text, node.Source.File, cancel, target)
                    : compiler.AnalyzeParsed(node.ParsedHeader!.Value, node.Source.Text, node.Source.File, cancel, target);
            }
            else if (node.Invalid) {
                results[node.Index] = Failed(node, node.GraphDiagnostics);
            }
        }

        // First pass is analysis-only even for produce: the workspace needs every sibling surface
        // and the consumer plan before it knows the producer subscription hooks. The produce pass
        // below then emits each domain exactly once with its hooks and async interfaces.
        var workspaceCatalog = _catalog;
        var failedDomains = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in TopologicalOrder(nodes)) {
            cancel.ThrowIfCancellationRequested();
            var failed = node.SiblingUses.FirstOrDefault(failedDomains.Contains);
            if (failed is not null) {
                var diagnostic = UseDiagnostic(node, failed, DiagnosticCodes.Refused,
                    $"Domain '{node.Header!.Name}' uses sibling domain '{failed}', which failed to compile.");
                results[node.Index] = Failed(node, [diagnostic]);
                failedDomains.Add(node.DomainId!);
                continue;
            }

            var options = _options with { Catalog = workspaceCatalog };
            var compiler = new PolyCompiler(workspaceCatalog, options, _frontEnd);
            var unit = compiler.AnalyzeParsed(node.ParsedHeader!.Value, node.Source.Text, node.Source.File, cancel, target);
            if (!unit.Succeeded || unit.Domain is null) {
                results[node.Index] = unit;
                failedDomains.Add(node.DomainId!);
                continue;
            }

            if (!usedSiblingIds.Contains(node.DomainId!)) {
                results[node.Index] = unit;
                continue;
            }

            ImportedContract surface;
            try {
                surface = _producer.ProduceFamily(unit.Domain);
            }
            // BOUNDARY: the producer's documented refusal for an unsupported public shape is
            // InvalidOperationException; any other exception is a bug and must not become a DSL error.
            catch (InvalidOperationException ex) {
                var diagnostic = new DiagnosticBuilder(node.Source.File, node.Source.Text).Unplaced(
                    Severities.Error, DiagnosticCodes.Refused,
                    $"Domain '{unit.DomainName ?? node.DomainId}' cannot be exported as a sibling contract: {ex.Message}");
                results[node.Index] = FailedWith(unit, diagnostic);
                failedDomains.Add(node.DomainId!);
                continue;
            }

            if (SurfacePayloadProblem(surface) is { } payloadProblem) {
                var diagnostic = new DiagnosticBuilder(node.Source.File, node.Source.Text).Unplaced(
                    Severities.Error, DiagnosticCodes.Refused,
                    $"Domain '{unit.DomainName ?? node.DomainId}' cannot export public action " +
                    $"'{payloadProblem.Action}' as a sibling contract: payload type '{payloadProblem.Type}' " +
                    "is not a primitive or a value type/enum on its surface.");
                results[node.Index] = FailedWith(unit, diagnostic);
                failedDomains.Add(node.DomainId!);
                continue;
            }

            workspaceCatalog = workspaceCatalog.With(new SiblingDomainLibrary(node.DomainId!, surface));
            results[node.Index] = unit;
        }

        var completed = results.Select(result => result!).ToList();
        RejectDuplicateViewRoutes(completed, nodes);
        RejectUnhostedSeeds(completed, nodes);
        var hooks = ComposeSubscriptionHooks(completed);
        RejectSeedsFiringPrincipalHooks(completed, nodes, hooks);
        var asyncByDomain = hooks
            .GroupBy(hook => hook.ProducerDomainName, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlySet<string>)group
                    .Select(SubscriptionHookFacts.InterfaceName)
                    .ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal);
        IReadOnlySet<string> AsyncForDomain(string domainName) =>
            asyncByDomain.TryGetValue(domainName, out var names)
                ? names
                : new HashSet<string>(StringComparer.Ordinal);

        if (!produce) {
            for (var index = 0; index < completed.Count; index++) {
                var unit = completed[index];
                if (unit.Domain is not { } domain)
                    continue;
                completed[index] = unit with {
                    SubscriptionHooks = hooks,
                    AsyncSubscriptionHookInterfaces = AsyncForDomain(domain.Name),
                };
            }
            return new WorkspaceCompileResult(completed);
        }

        var finalResults = completed.Select(unit => unit).ToList();
        var finalFailedDomains = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in TopologicalOrder(nodes)) {
            cancel.ThrowIfCancellationRequested();
            var unit = completed[node.Index];
            if (!unit.Succeeded || unit.Domain is not { } domain) {
                finalResults[node.Index] = unit with { SubscriptionHooks = hooks };
                continue;
            }
            var failedSibling = node.SiblingUses.FirstOrDefault(finalFailedDomains.Contains);
            if (failedSibling is not null) {
                var diagnostic = UseDiagnostic(node, failedSibling, DiagnosticCodes.Refused,
                    $"Domain '{node.Header!.Name}' uses sibling domain '{failedSibling}', which failed to compile.");
                finalResults[node.Index] = Failed(node, [diagnostic]);
                finalFailedDomains.Add(node.DomainId!);
                continue;
            }
            var asyncInterfaces = AsyncForDomain(domain.Name);
            // Analysis does not depend on producer subscription hooks: those are lowering/emit
            // inputs. Reuse the pass-1 domain, analysis and session, changing only the session's
            // hook options so lowering prints the final hook dispatch without re-parsing,
            // re-loading or re-analyzing the document.
            // Pass 1 only analyzes, so the domain has no lowered module yet and attaching the
            // hook-only session copy cannot evict one; WithSubscriptionHooks enforces that invariant.
            IReadOnlyList<SubscriptionHook> domainHooks = hooks.Count == 0
                ? []
                : [.. hooks.Where(hook =>
                    string.Equals(hook.ProducerDomainName, domain.Name, StringComparison.Ordinal)
                    || string.Equals(hook.ConsumerDomainName, domain.Name, StringComparison.Ordinal))];
            var produceSession = unit.Session!
                .WithSubscriptionHooks(domain, domainHooks, asyncInterfaces);
            CompileResult produced;
            using (var documentSpan = PolyTracing.Start("compile.document")) {
                documentSpan?.SetTag("file", node.Source.File);
                documentSpan?.SetTag("produce", true);
                documentSpan?.SetTag("domain", domain.Name);
                documentSpan?.SetTag("purpose", "workspace-produce");
                try {
                    produced = PolyCompiler.ProduceParsed(
                        produceSession, domain, unit.Analysis!, node.Source.File,
                        _frontEnd, node.Header!, node.Source.Text, includeRuntimeSource: false);
                    documentSpan?.SetTag("diagnostics", produced.Diagnostics.Count);
                    if (documentSpan is not null && !produced.Succeeded) {
                        var errors = produced.Diagnostics.Count(diagnostic => diagnostic.IsError);
                        PolyTracing.RecordError(documentSpan, errors == 1 ? "1 error diagnostic" : $"{errors} error diagnostics");
                    }
                }
                catch (Exception ex) {
                    PolyTracing.RecordException(documentSpan, ex);
                    throw;
                }
            }
            var compiled = produced with {
                Diagnostics = [.. unit.Diagnostics, .. produced.Diagnostics],
                SubscriptionHooks = hooks,
                AsyncSubscriptionHookInterfaces = asyncInterfaces,
            };
            finalResults[node.Index] = compiled;
            if (!compiled.Succeeded || compiled.Domain is null)
                finalFailedDomains.Add(node.DomainId!);
        }
        WorkspaceCSharpGenerator.ReprintCrossDomainProducerHandlers(finalResults);
        return new WorkspaceCompileResult(finalResults);
    }

    /// <summary>
    /// Refuses modeled seed blocks when no composition HTTP host in this workspace will run them, so
    /// an accepted seed declaration is never silently dropped by the generated output.
    /// </summary>
    private static void RejectUnhostedSeeds(List<CompileResult> completed, IReadOnlyList<Node> nodes) {
        if (completed.Any(IsCompositionHttpHost))
            return;
        for (var index = 0; index < completed.Count; index++) {
            var unit = completed[index];
            if (!unit.Succeeded || unit.Domain is not { } domain || domain.Seeds.Count == 0)
                continue;
            var node = nodes[index];
            var diagnostic = new DiagnosticBuilder(node.Source.File, node.Source.Text)
                .Unplaced(Severities.Error, DiagnosticCodes.Refused,
                    $"Domain '{domain.Name}' declares modeled seeds, but this workspace has no composition HTTP host to run them. Add a composition domain with views, routed actions, ports or hubs and 'uses http', or remove the seed block.");
            completed[index] = unit with {
                Diagnostics = [.. unit.Diagnostics, diagnostic],
                Files = [],
            };
        }
    }

    /// <summary>
    /// Refuses a modeled seed record whose create enters a stage an in-process subscriber reading
    /// <c>actor</c> observes (#1504 slice 7): seeding runs with no operation principal, so that
    /// create would always refuse <c>Unauthenticated</c>. A seed whose own create reads the actor is
    /// <c>DMSEED005</c> at analysis; this is the cross-domain half, known once hooks are composed.
    /// </summary>
    private static void RejectSeedsFiringPrincipalHooks(
        List<CompileResult> completed, IReadOnlyList<Node> nodes, IReadOnlyList<SubscriptionHook> hooks) {
        for (var index = 0; index < completed.Count; index++) {
            var unit = completed[index];
            if (!unit.Succeeded || unit.Domain is not { } domain || domain.Seeds.Count == 0)
                continue;
            var refused = domain.Seeds
                .SelectMany(seed => seed.Records.Select(record => (Seed: seed.Name, record.Entity)))
                .Where(item => domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>().FirstOrDefault(entity =>
                        string.Equals(entity.Name, item.Entity, StringComparison.Ordinal))?.InitialStage is { } initial
                    && hooks.Any(hook => hook.CarriesPrincipal
                        && string.Equals(hook.ProducerDomainName, domain.Name, StringComparison.Ordinal)
                        && string.Equals(hook.ProducerEntityName, item.Entity, StringComparison.Ordinal)
                        && string.Equals(hook.ObservableName, initial.Name, StringComparison.Ordinal)))
                .Distinct()
                .ToList();
            if (refused.Count == 0)
                continue;
            var node = nodes[index];
            var builder = new DiagnosticBuilder(node.Source.File, node.Source.Text);
            completed[index] = unit with {
                Diagnostics = [
                    .. unit.Diagnostics,
                    .. refused.Select(item => builder.Unplaced(Severities.Error, DiagnosticCodes.Refused,
                        $"Seed '{item.Seed}' creates '{item.Entity}', whose initial stage fires a subscription that reads 'actor'; seeding runs with no operation principal.")),
                ],
                Files = [],
            };
        }
    }

    private static bool IsCompositionHttpHost(CompileResult unit) {
        if (!unit.Succeeded || unit.Domain is not { } domain)
            return false;
        if (domain.Extensions.Any(id => id is "storage" or "persistence" or "sqlite" or "sqlserver" or "mysql"))
            return false;
        if (!domain.Extensions.Contains("http", StringComparer.Ordinal))
            return false;
        if (domain.Views.Count > 0 || domain.Hubs.Count > 0 || domain.Ports.Count > 0)
            return true;
        foreach (var entity in domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>()) {
            foreach (var action in entity.Actions.Concat(entity.InitialStage?.Actions ?? [])) {
                if (action.Route is not null)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Refuses one method and route path mapped by views or routed composition actions in more than
    /// one domain (case-insensitive, as ASP.NET route matching is). Both documents get a
    /// <c>DSL0004</c> refusal so no host is generated with an ambiguous route map.
    /// </summary>
    private static void RejectDuplicateViewRoutes(List<CompileResult> completed, IReadOnlyList<Node> nodes) {
        var byRoute = new Dictionary<(string Method, string Path), List<(int Index, string Domain, string Owner, bool IsHub)>>(
            RouteKeyComparer.Instance);
        for (var index = 0; index < completed.Count; index++) {
            var unit = completed[index];
            if (unit.Domain is not { } domain || !unit.Succeeded)
                continue;
            foreach (var view in domain.Views) {
                if (string.IsNullOrEmpty(view.RoutePath))
                    continue;
                var key = ("GET", NormalizeRoutePath(view.RoutePath));
                if (!byRoute.TryGetValue(key, out var list))
                    byRoute[key] = list = [];
                list.Add((index, domain.Name, $"view '{domain.Name}.{view.Name}'", false));
            }
            foreach (var entity in domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>()) {
                var initialActions = entity.InitialStage?.Actions ?? [];
                foreach (var action in entity.Actions.Concat(initialActions)) {
                    if (action.Route is not { } route)
                        continue;
                    var key = (route.Method.ToUpperInvariant(), NormalizeRoutePath(route.Path));
                    if (!byRoute.TryGetValue(key, out var list))
                        byRoute[key] = list = [];
                    list.Add((index, domain.Name, $"action '{domain.Name}.{entity.Name}.{action.Name}'", false));
                }
            }
            foreach (var hub in domain.Hubs) {
                if (string.IsNullOrEmpty(hub.Path))
                    continue;
                var key = ("HUB", NormalizeRoutePath(hub.Path));
                if (!byRoute.TryGetValue(key, out var list))
                    byRoute[key] = list = [];
                list.Add((index, domain.Name, $"hub '{domain.Name}.{hub.Name}'", true));
            }
            foreach (var port in domain.Ports) {
                foreach (var operation in port.Operations) {
                    if (string.IsNullOrEmpty(operation.Path))
                        continue;
                    var key = (operation.Method.ToUpperInvariant(), NormalizeRoutePath(operation.Path));
                    if (!byRoute.TryGetValue(key, out var list))
                        byRoute[key] = list = [];
                    list.Add((index, domain.Name, $"port '{domain.Name}.{port.Name}.{operation.Name}'", false));
                }
            }
        }

        var errors = new Dictionary<int, List<CompileDiagnostic>>();
        foreach (var ((method, route), entries) in byRoute) {
            var domains = entries.Select(entry => entry.Domain).Distinct(StringComparer.Ordinal).ToList();
            if (domains.Count < 2)
                continue;
            foreach (var entry in entries) {
                var others = entries
                    .Where(candidate => candidate.Index != entry.Index)
                    .Select(candidate => $"'{candidate.Owner}'")
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(name => name, StringComparer.Ordinal);
                var message =
                    $"{Capitalize(entry.Owner)} maps {method} route '{route}', which is also mapped by "
                    + $"{string.Join(", ", others)}. A workspace cannot map one route in more than one domain.";
                var node = nodes[entry.Index];
                var diagnostic = new DiagnosticBuilder(node.Source.File, node.Source.Text)
                    .Unplaced(Severities.Error, DiagnosticCodes.Refused, message);
                if (!errors.TryGetValue(entry.Index, out var list))
                    errors[entry.Index] = list = [];
                list.Add(diagnostic);
            }
        }

        foreach (var pathGroup in byRoute
                     .SelectMany(pair => pair.Value.Select(entry => (
                         Path: pair.Key.Path, entry.Index, entry.Domain, entry.Owner, entry.IsHub)))
                     .GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase)) {
            if (!pathGroup.Any(item => item.IsHub) || !pathGroup.Any(item => !item.IsHub))
                continue;
            foreach (var entry in pathGroup) {
                var node = nodes[entry.Index];
                var others = pathGroup
                    .Where(candidate => candidate.Index != entry.Index || candidate.Owner != entry.Owner)
                    .Select(candidate => $"'{candidate.Owner}'")
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(name => name, StringComparer.Ordinal);
                var message =
                    $"{Capitalize(entry.Owner)} maps path '{entry.Path}', which is also mapped by "
                    + $"{string.Join(", ", others)}. A workspace cannot map one path as both a hub and an HTTP route.";
                var diagnostic = new DiagnosticBuilder(node.Source.File, node.Source.Text)
                    .Unplaced(Severities.Error, DiagnosticCodes.Refused, message);
                if (!errors.TryGetValue(entry.Index, out var list))
                    errors[entry.Index] = list = [];
                list.Add(diagnostic);
            }
        }

        var portNames = new Dictionary<string, List<(int Index, string Domain, string Port)>>(StringComparer.Ordinal);
        for (var index = 0; index < completed.Count; index++) {
            var unit = completed[index];
            if (unit.Domain is not { } domain || !unit.Succeeded)
                continue;
            foreach (var port in domain.Ports) {
                if (!portNames.TryGetValue(port.Name, out var list))
                    portNames[port.Name] = list = [];
                list.Add((index, domain.Name, port.Name));
            }
        }
        foreach (var (portName, entries) in portNames) {
            var domains = entries.Select(entry => entry.Domain).Distinct(StringComparer.Ordinal).ToList();
            if (domains.Count < 2)
                continue;
            foreach (var entry in entries) {
                var others = entries
                    .Where(candidate => candidate.Index != entry.Index)
                    .Select(candidate => $"domain '{candidate.Domain}'")
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(name => name, StringComparer.Ordinal);
                var node = nodes[entry.Index];
                var diagnostic = new DiagnosticBuilder(node.Source.File, node.Source.Text)
                    .Unplaced(Severities.Error, DiagnosticCodes.Refused,
                        $"Domain '{entry.Domain}' declares port '{portName}', which is also declared by {string.Join(", ", others)}. Port interface names share the generated Host namespace, so a workspace cannot declare one port name in more than one domain.");
                if (!errors.TryGetValue(entry.Index, out var list))
                    errors[entry.Index] = list = [];
                list.Add(diagnostic);
            }
        }

        foreach (var (index, diagnostics) in errors) {
            var unit = completed[index];
            completed[index] = unit with {
                Diagnostics = [.. unit.Diagnostics, .. diagnostics],
                Files = [],
            };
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

    private static string Capitalize(string text) =>
        string.IsNullOrEmpty(text) ? text : char.ToUpperInvariant(text[0]) + text[1..];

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

    private static IReadOnlyList<SubscriptionHook> ComposeSubscriptionHooks(IReadOnlyList<CompileResult> units) {
        var byDomain = new Dictionary<string, CompileResult>(StringComparer.Ordinal);
        foreach (var unit in units) {
            if (unit.Domain is { } domain)
                byDomain.TryAdd(domain.Name, unit);
        }
        var hooks = new List<SubscriptionHook>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var unit in units) {
            if (unit.Domain is not { } consumerDomain || unit.Analysis is not { } consumerAnalysis)
                continue;
            var plan = consumerAnalysis.GetMetadata<DomainSubscriptionPlanMetadata>(consumerDomain);
            if (plan is null || plan.Entries.Count == 0)
                continue;
            foreach (var entry in plan.Entries) {
                if (!DomainModuleLowering.SubscriptionPlanEntryLowerable(consumerDomain, entry))
                    continue;
                // Same-domain stage subscriptions are dispatched in-process by entity lowering.
                if (string.Equals(entry.ProducerDomainName, consumerDomain.Name, StringComparison.Ordinal))
                    continue;
                byDomain.TryGetValue(entry.ProducerDomainName, out var producerUnit);
                var producerDomain = producerUnit?.Domain;
                var carried = new List<SubscriptionHookField>(entry.CarriedFields.Count);
                var resolved = true;
                foreach (var name in entry.CarriedFields) {
                    if (!TryResolveHookCarriedField(consumerDomain, producerDomain, producerUnit?.Analysis, entry, name,
                            out var field)) {
                        resolved = false;
                        break;
                    }
                    carried.Add(field);
                }
                if (!resolved)
                    continue;
                var hook = new SubscriptionHook(
                    entry.SubscriptionId,
                    entry.ConsumerDomainName,
                    entry.ConsumerEntityName,
                    entry.ConsumerStageName,
                    entry.RelationshipName,
                    entry.ProducerDomainName,
                    entry.ProducerEntityName,
                    entry.ObservableKind,
                    entry.ObservableName,
                    entry.ProducerKeyPropertyName,
                    carried) {
                    IsBoundary = entry.IsBoundary,
                    BoundaryReason = entry.BoundaryReason,
                    CarriesPrincipal = entry.ReadsActor && !entry.IsBoundary,
                };
                if (seen.Add(hook.SubscriptionId))
                    hooks.Add(hook);
            }
        }
        return [.. AllocateSubscriptionHookNames(units, hooks)
            .OrderBy(hook => hook.ProducerDomainName, StringComparer.Ordinal)
            .ThenBy(hook => SubscriptionHookFacts.InterfaceName(hook), StringComparer.Ordinal)
            .ThenBy(hook => hook.SubscriptionId, StringComparer.Ordinal)];
    }

    private static List<SubscriptionHook> AllocateSubscriptionHookNames(
        IReadOnlyList<CompileResult> units,
        IReadOnlyList<SubscriptionHook> hooks) {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var authoredParameters = new HashSet<string>(StringComparer.Ordinal);
        foreach (var unit in units) {
            if (unit.Domain is not { } domain)
                continue;
            foreach (var type in domain.Types)
                used.Add(type.Name);
            foreach (var entity in domain.Types.OfType<Entity>()) {
                foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions)))
                    foreach (var parameter in action.Parameters)
                        authoredParameters.Add(parameter.Name);
                foreach (var import in domain.ImportedContracts)
                    foreach (var surface in import.EntitySurfaces)
                        if (string.Equals(surface.Entity, entity.Name, StringComparison.Ordinal))
                            used.Add(CrossDomainPorts.InterfaceName(import, surface));
            }
        }
        var byId = new Dictionary<string, SubscriptionHook>(StringComparer.Ordinal);
        foreach (var hook in hooks.OrderBy(candidate => candidate.SubscriptionId, StringComparer.Ordinal)) {
            var baseName = SubscriptionHookFacts.BaseName(hook);
            var candidate = baseName;
            for (var suffix = 2; ; suffix++) {
                var interfaceName = "I" + candidate + "Subscriber";
                var parameterName = Poly.DomainModeling.Meaning.DomainTypeMapping.ToCamelCase(candidate + "Subscriber");
                if (!authoredParameters.Contains(parameterName) && used.Add(interfaceName)) {
                    byId[hook.SubscriptionId] = hook with { GeneratedName = candidate };
                    break;
                }
                candidate = baseName + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        return [.. hooks.Select(hook => byId.TryGetValue(hook.SubscriptionId, out var named) ? named : hook)];
    }

    private static bool TryResolveHookCarriedField(
        Domain consumerDomain,
        Domain? producerDomain,
        INodeMetadataProvider? producerAnalysis,
        SubscriptionPlanEntry entry,
        string name,
        out SubscriptionHookField field) {
        field = null!;
        if (producerDomain is not null
            && string.Equals(entry.ProducerDomainName, producerDomain.Name, StringComparison.Ordinal)) {
            var producer = producerDomain.Types.OfType<Entity>().FirstOrDefault(entity =>
                string.Equals(entity.Name, entry.ProducerEntityName, StringComparison.Ordinal));
            if (producer is not null
                && DirectRelationshipFacts.TryGetProperty(producerDomain, producer, name, producerAnalysis, out var property)) {
                field = new SubscriptionHookField(
                    property.Name,
                    property.Type.TypeName,
                    IsEnumType(producerDomain, consumerDomain, property.Type.TypeName),
                    property.Constraints.OfType<OptionalConstraint>().Any());
                return true;
            }
        }
        foreach (var contract in consumerDomain.ImportedContracts) {
            if (entry.ProducerContractName is { Length: > 0 } wantedContract
                && !string.Equals(contract.Name, wantedContract, StringComparison.Ordinal)
                && !string.Equals(contract.SourceIdentifier, wantedContract, StringComparison.Ordinal))
                continue;
            var surface = contract.EntitySurfaces.FirstOrDefault(candidate =>
                string.Equals(candidate.Entity, entry.ProducerEntityName, StringComparison.Ordinal));
            var contractField = surface?.Fields.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, name, StringComparison.Ordinal));
            if (contractField is null)
                continue;
            field = new SubscriptionHookField(
                contractField.Name,
                contractField.TypeName,
                IsEnumType(producerDomain, consumerDomain, contractField.TypeName),
                contractField.IsOptional);
            return true;
        }
        foreach (var contract in producerDomain?.ImportedContracts ?? []) {
            if (entry.ProducerContractName is { Length: > 0 } wantedContract
                && !string.Equals(contract.Name, wantedContract, StringComparison.Ordinal)
                && !string.Equals(contract.SourceIdentifier, wantedContract, StringComparison.Ordinal))
                continue;
            var surface = contract.EntitySurfaces.FirstOrDefault(candidate =>
                string.Equals(candidate.Entity, entry.ProducerEntityName, StringComparison.Ordinal));
            var contractField = surface?.Fields.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, name, StringComparison.Ordinal));
            if (contractField is null)
                continue;
            field = new SubscriptionHookField(
                contractField.Name,
                contractField.TypeName,
                IsEnumType(producerDomain, consumerDomain, contractField.TypeName),
                contractField.IsOptional);
            return true;
        }
        return false;
    }

    private static bool IsEnumType(Domain? producerDomain, Domain consumerDomain, string typeName) =>
        producerDomain is not null
        && (producerDomain.Types.OfType<EnumType>().Any(candidate =>
                string.Equals(candidate.Name, typeName, StringComparison.Ordinal))
            || producerDomain.ImportedContracts.Any(contract => contract.Enums.Any(candidate =>
                string.Equals(candidate.Name, typeName, StringComparison.Ordinal))))
        || consumerDomain.Types.OfType<EnumType>().Any(candidate =>
            string.Equals(candidate.Name, typeName, StringComparison.Ordinal))
        || consumerDomain.ImportedContracts.Any(contract => contract.Enums.Any(candidate =>
            string.Equals(candidate.Name, typeName, StringComparison.Ordinal)));

    private WorkspaceCompileResult TargetFailure(IReadOnlyList<WorkspaceDocument> documents, string message) {
        var units = documents.Select(document => new CompileResult(
            document.File,
            null,
            [new DiagnosticBuilder(document.File, document.Text).Unplaced(
                Severities.Error, DiagnosticCodes.UnknownTarget, message)],
            [],
            null,
            null,
            null,
            null)).ToList();
        return new WorkspaceCompileResult(units);
    }

    private static void ValidateDuplicates(IReadOnlyDictionary<string, List<Node>> docsById) {
        foreach (var (_, group) in docsById) {
            if (group.Count < 2)
                continue;
            var files = string.Join(", ", group.Select(node => node.Source.File).OrderBy(file => file, StringComparer.Ordinal));
            foreach (var node in group) {
                var message =
                    $"Domain name '{node.Header!.Name}' is declared by more than one document ({files}). " +
                    "Domain names must be unique in a workspace.";
                node.GraphDiagnostics.Add(new DiagnosticBuilder(node.Source.File, node.Source.Text)
                    .Unplaced(Severities.Error, DiagnosticCodes.Refused, message));
                node.Invalid = true;
            }
        }
    }

    private void ValidateLibraryCollisions(IReadOnlyList<Node> nodes) {
        foreach (var node in nodes) {
            if (node.DomainId is not { } id)
                continue;
            if (!_catalog.Contains(id) && !_catalog.IsUnavailable(id))
                continue;
            var message =
                $"Domain '{node.Header!.Name}' maps to sibling domain id '{id}', which collides with " +
                $"library id '{id}' in the catalog. Sibling domain ids and library ids must not collide.";
            node.GraphDiagnostics.Add(new DiagnosticBuilder(node.Source.File, node.Source.Text)
                .Unplaced(Severities.Error, DiagnosticCodes.Refused, message));
            node.Invalid = true;
        }
    }

    private void ValidateUses(IReadOnlyList<Node> nodes, IReadOnlyDictionary<string, List<Node>> docsById) {
        foreach (var node in nodes) {
            if (node.Header is not { } header)
                continue;
            var known = _catalog.KnownIds
                .Concat(docsById.Keys.Where(id => !string.Equals(id, node.DomainId, StringComparison.Ordinal)))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray();
            var knownList = string.Join(", ", known);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var uses = header.Uses;
            var tokens = header.UsesTokens;
            for (var i = 0; i < uses.Count; i++) {
                var id = uses[i];
                var token = i < tokens.Count ? tokens[i] : null;
                if (!seen.Add(id)) {
                    AddUseError(node, token, DiagnosticCodes.DuplicateExtension,
                        $"Domain lists extension '{id}' more than once.");
                    node.Invalid = true;
                    continue;
                }
                if (docsById.ContainsKey(id)) {
                    node.SiblingUses.Add(id);
                    continue;
                }
                if (_catalog.Contains(id))
                    continue;
                if (_catalog.IsUnavailable(id)) {
                    AddUseError(node, token, DiagnosticCodes.UnknownExtension,
                        _catalog.ExtensionError(id)!);
                    node.Invalid = true;
                    continue;
                }
                AddUseError(node, token, DiagnosticCodes.UnknownExtension,
                    $"Unknown domain extension '{id}'. Known ids: {knownList}.");
                node.Invalid = true;
            }
        }
    }

    private static void ValidateCycles(IReadOnlyList<Node> nodes, IReadOnlyDictionary<string, List<Node>> docsById) {
        var graph = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var node in nodes) {
            if (node.DomainId is { } id && docsById[id].Count == 1)
                graph[id] = node;
        }

        var index = 0;
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowLink = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var cyclic = new List<List<string>>();

        foreach (var id in graph.Keys.OrderBy(value => value, StringComparer.Ordinal))
            if (!indices.ContainsKey(id))
                StrongConnect(id);

        foreach (var component in cyclic) {
            var orderedIds = component.OrderBy(value => value, StringComparer.Ordinal).ToList();
            var idsInComponent = orderedIds.ToHashSet(StringComparer.Ordinal);
            foreach (var id in orderedIds) {
                var node = graph[id];
                var dependency = node.SiblingUses.First(target => idsInComponent.Contains(target));
                var message =
                    $"Domain '{node.Header!.Name}' is part of a uses cycle ({string.Join(", ", orderedIds)}). " +
                    "A workspace domain graph must be acyclic.";
                AddUseError(node, FindUseToken(node, dependency), DiagnosticCodes.Refused, message);
                node.Invalid = true;
            }
        }
        return;

        void StrongConnect(string id) {
            indices[id] = index;
            lowLink[id] = index;
            index++;
            stack.Push(id);
            onStack.Add(id);

            var node = graph[id];
            foreach (var target in node.SiblingUses.OrderBy(value => value, StringComparer.Ordinal)) {
                if (!graph.ContainsKey(target))
                    continue;
                if (!indices.ContainsKey(target)) {
                    StrongConnect(target);
                    lowLink[id] = Math.Min(lowLink[id], lowLink[target]);
                }
                else if (onStack.Contains(target)) {
                    lowLink[id] = Math.Min(lowLink[id], indices[target]);
                }
            }

            if (lowLink[id] != indices[id])
                return;
            var component = new List<string>();
            string member;
            do {
                member = stack.Pop();
                onStack.Remove(member);
                component.Add(member);
            } while (!string.Equals(member, id, StringComparison.Ordinal));
            if (component.Count > 1 || node.SiblingUses.Contains(id, StringComparer.Ordinal))
                cyclic.Add(component);
        }
    }

    private static void PropagateInvalidDependencies(
        IReadOnlyList<Node> nodes, IReadOnlyDictionary<string, List<Node>> docsById) {
        var changed = true;
        while (changed) {
            changed = false;
            foreach (var node in nodes) {
                if (node.Header is null || node.Invalid)
                    continue;
                var bad = node.SiblingUses.FirstOrDefault(dependency =>
                    docsById.TryGetValue(dependency, out var targets) && targets.Any(target => target.Invalid));
                if (bad is null)
                    continue;
                var message =
                    $"Domain '{node.Header.Name}' uses sibling domain '{bad}', which failed workspace validation.";
                AddUseError(node, FindUseToken(node, bad), DiagnosticCodes.Refused, message);
                node.Invalid = true;
                changed = true;
            }
        }
    }

    private static IReadOnlyList<Node> TopologicalOrder(IReadOnlyList<Node> nodes) {
        var remaining = nodes
            .Where(node => node.Header is not null && !node.Invalid)
            .ToList();
        var ordered = new List<Node>();
        var done = new HashSet<string>(StringComparer.Ordinal);
        while (remaining.Count > 0) {
            var next = remaining
                .Where(node => node.SiblingUses.All(done.Contains))
                .OrderBy(node => node.DomainId, StringComparer.Ordinal)
                .FirstOrDefault();
            if (next is null) {
                // Cycle validation already refused every cyclic component; this is a programming error.
                throw new InvalidOperationException("Workspace domain graph has an unrefused cycle.");
            }
            ordered.Add(next);
            remaining.Remove(next);
            done.Add(next.DomainId!);
        }
        return ordered;
    }

    private static FrontEndUse? FindUseToken(Node node, string id) {
        if (node.Header is not { } header)
            return null;
        for (var i = 0; i < header.Uses.Count && i < header.UsesTokens.Count; i++) {
            if (string.Equals(header.Uses[i], id, StringComparison.Ordinal))
                return header.UsesTokens[i];
        }
        return null;
    }

    private static void AddUseError(Node node, FrontEndUse? use, string code, string message) {
        var builder = new DiagnosticBuilder(node.Source.File, node.Source.Text);
        node.GraphDiagnostics.Add(use is null
            ? builder.Unplaced(Severities.Error, code, message)
            : builder.Span(use.Start, use.Length, Severities.Error, code, message, ""));
    }

    private static CompileDiagnostic UseDiagnostic(Node node, string id, string code, string message) =>
        FindUseToken(node, id) is { } use
            ? new DiagnosticBuilder(node.Source.File, node.Source.Text)
                .Span(use.Start, use.Length, Severities.Error, code, message, "")
            : new DiagnosticBuilder(node.Source.File, node.Source.Text)
                .Unplaced(Severities.Error, code, message);

    private static CompileResult Failed(Node node, IReadOnlyList<CompileDiagnostic> diagnostics) =>
        new(node.Source.File, node.Header?.Name, diagnostics, [], null, null, null, null);

    private static CompileResult FailedWith(CompileResult unit, CompileDiagnostic diagnostic) =>
        unit with {
            Diagnostics = [.. unit.Diagnostics, diagnostic],
            Files = [],
        };

    private static (string Action, string Type)? SurfacePayloadProblem(ImportedContract surface) {
        foreach (var endpoint in surface.Endpoints) {
            var type = endpoint.PayloadType.TypeName;
            if (ContractValueShape.IsBuiltInClrType(type))
                continue;
            if (surface.Types.Any(candidate => string.Equals(candidate.Name, type, StringComparison.Ordinal)))
                continue;
            if (surface.Enums.Any(candidate => string.Equals(candidate.Name, type, StringComparison.Ordinal)))
                continue;
            if (surface.NamedTypes.Any(candidate => string.Equals(candidate.Name, type, StringComparison.Ordinal)))
                continue;
            return (endpoint.SourceName ?? endpoint.Name, type);
        }
        return null;
    }

    private sealed class Node(int index, WorkspaceDocument source) {
        public int Index { get; } = index;
        public WorkspaceDocument Source { get; } = source;
        public FrontEndDocument? Header { get; set; }
        public FrontEndDocumentResult? ParsedHeader { get; set; }
        public string? DomainId { get; set; }
        public bool Invalid { get; set; }
        public List<CompileDiagnostic> GraphDiagnostics { get; } = [];
        public List<string> SiblingUses { get; } = [];
    }

    private sealed class SiblingDomainLibrary(string id, ImportedContract surface) : IDomainLibrary {
        public string Id => id;

        public void Register(SessionBuilder builder) {
            ArgumentNullException.ThrowIfNull(builder);
            builder.AddContract(surface);
        }
    }
}
