using System.Collections.Immutable;
using Poly.Diagnostics;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Runtime;
using Poly.DomainModeling.Runtime.Support;
using Poly.Interpretation;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Lowering;

namespace Poly.DomainModeling.Compile;

/// <summary>
/// Compilation unit: Domain facts plus the concepts its <see cref="Domain.Extensions"/>
/// load (language tables, folds, meaning, type maps, artifacts). Not an MCP session.
/// The only assembler — unknown extension ids fail closed.
/// </summary>
public sealed partial class DomainSession {
    public Domain? Domain { get; }

    public IReadOnlyList<string> Extensions { get; }

    /// <summary>One entry per library and pipeline stage it enters, in registration order.</summary>
    public IReadOnlyList<StageContribution> Contributions { get; }

    public AnnotationRegistry Annotations { get; }

    public ExpressionFormRegistry ExpressionForms { get; }

    public DomainTypeMap TypeMaps { get; }

    /// <summary>Neutral library-contributed session extensions, frozen at build.</summary>
    public SessionExtensionRegistry SessionExtensions { get; }

    public ExpressionMeaning Meaning { get; }

    /// <summary>Primitive types loaded libraries seed, keyed by library id.</summary>
    public IReadOnlyList<(string LibraryId, string Name, PrimitiveSemantics Semantics)> PrimitiveSeeds { get; }

    /// <summary>
    /// Contract surfaces libraries contributed from <see cref="IDomainLibrary.Register"/>.
    /// <c>uses &lt;id&gt;</c> seeds the matching surface onto the resolved domain.
    /// </summary>
    public IReadOnlyList<ContractContribution> ContractContributions { get; }

    /// <summary>The inputs this session's libraries were selected from; a reload reuses them.</summary>
    public SessionOptions Options { get; }

    /// <summary>
    /// The host target this compilation is for (<c>posix</c>, <c>windows</c>), or <c>null</c>
    /// when the host named none. A host fact (spike #413 decision 3): not a <c>uses</c> id,
    /// not a <see cref="Domain"/> fact, and never implied by the ids the source lists.
    /// Analysis compares it with each target-declaring contract contribution.
    /// </summary>
    public string? Target => Options.Target;

    public IReadOnlyList<IArtifactContributor> Artifacts { get; }

    internal IReadOnlyList<INodeAnalyzer> Analyzers { get; }

    /// <summary>
    /// Copies the platform's reader found, bound at build time and frozen for this session.
    /// Analysis checks each with the assign checks.
    /// </summary>
    public IReadOnlyList<ObservedFlow> ObservedFlows { get; }

    /// <summary>
    /// Acknowledgements of the diagnostics the <see cref="ObservedFlows"/> checks emit, frozen
    /// with the session. A change needs a new session (and a new <see cref="Domain"/> instance
    /// before lowering).
    /// </summary>
    public IReadOnlyList<DiagnosticAllowance> DiagnosticAllowances { get; }

    /// <summary>
    /// Compilers libraries added at <see cref="SessionBuilder.AddConstraintCompiler"/>.
    /// Empty when no loaded library compiles a constraint into the produced method.
    /// Core applies them once, inside lowering, so print and the interpreter share the result.
    /// </summary>
    public IReadOnlyList<IConstraintCompiler> ConstraintCompilers { get; }

    /// <summary>
    /// The catalog the most recent <see cref="Lower"/> or Emit produced. It is a read-only "last"
    /// view for diagnostics and legacy callers; a produce gate reads the catalog returned by its
    /// own emit instead, so overlapping runs on one session never swap findings.
    /// </summary>
    public ArtifactCatalog ArtifactCatalog { get; private set; } = new();

    /// <summary>
    /// Times this session has run VM analysis of a lowered module.
    /// <see cref="Compile"/> increments it. The same domain, domain analysis,
    /// and module reference do not increment it again.
    /// </summary>
    internal int VmAnalysisCount { get; private set; }

    private readonly object _vmAnalysisGate = new();
    private CompiledDomain? _compiled;

    internal const string ScaffoldingType = "scaffolding";
    public const string EntityType = "entity";
    private const string AnalysisReportType = "analysis-report";
    private const string CatalogReferenceReportType = "catalog-reference-report";
    private const string SourceDomainType = "source-domain";
    private const string SourceEntityType = "source-entity";
    private const string LowerProducer = "Lower";

    private Analyzer? _analyzer;

    /// <summary>The session's analysis pipeline: core's passes plus library analyzers.</summary>
    private Analyzer Analyzer => _analyzer ??= BuildAnalyzer();

    private Analyzer BuildAnalyzer() {
        RequireCoreLoaded();
        return new Analyzer(Analyzers);
    }

    public void RequireCoreLoaded() {
        if (!Contributions.Any(contribution =>
                contribution.Stage == PipelineStage.Load && contribution.LibraryId == CoreLibrary.CoreId))
            throw new InvalidOperationException("The compilation pipeline requires the core library loaded at Load.");
    }

    internal DomainSession(
        Domain? domain,
        IReadOnlyList<string> extensions,
        SessionOptions options,
        AnnotationRegistry annotations,
        ExpressionFormRegistry expressionForms,
        DomainTypeMap typeMaps,
        SessionExtensionRegistry sessionExtensions,
        ExpressionMeaning meaning,
        IReadOnlyList<IArtifactContributor>? artifacts = null,
        IReadOnlyList<INodeAnalyzer>? analyzers = null,
        IReadOnlyList<StageContribution>? contributions = null,
        IReadOnlyList<(string LibraryId, string Name, PrimitiveSemantics Semantics)>? primitiveSeeds = null,
        IReadOnlyList<IConstraintCompiler>? constraintCompilers = null,
        IReadOnlyList<ObservedFlow>? observedFlows = null,
        IReadOnlyList<DiagnosticAllowance>? diagnosticAllowances = null,
        IReadOnlyList<ContractContribution>? contractContributions = null,
        Poly.Introspection.ITypeSystem? targetTypeSystem = null) {
        Domain = domain;
        _explicitTargetTypeSystem = targetTypeSystem;
        if (targetTypeSystem is not null) {
            TargetTypeSystem = targetTypeSystem;
        }
        else {
            // No C# default: the session layers the domain language on the host's explicit target, else on the
            // neutral CLR type system (owner ruling 2026-12-17). A host that wants C# rules supplies CSharpTypeSystem.
            TargetTypeSystem = new DomainTypeSystem(typeMaps, options.TargetTypeSystem ?? Poly.Introspection.ClrTypeSystem.Shared);
        }
        Extensions = extensions;
        Annotations = annotations;
        ExpressionForms = expressionForms;
        TypeMaps = typeMaps;
        SessionExtensions = sessionExtensions;
        Meaning = meaning;
        Artifacts = artifacts ?? [];
        Analyzers = analyzers ?? [];
        Contributions = contributions ?? [];
        PrimitiveSeeds = primitiveSeeds ?? [];
        ConstraintCompilers = constraintCompilers ?? [];
        ObservedFlows = observedFlows ?? [];
        DiagnosticAllowances = diagnosticAllowances ?? [];
        ContractContributions = contractContributions ?? [];
        Options = options;
        // `with` bypasses SessionOptions, so the session is the one place a blank target fails.
        if (options.Target is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(options.Target, nameof(SessionOptions.Target));
    }

    /// <summary>
    /// Returns a session with the same language tables, contributions, and domain and the given
    /// host target; the same session when the target is unchanged. The target must be non-blank
    /// when present: an empty host fact is a caller bug, not "no target".
    /// </summary>
    public DomainSession WithTarget(string? target) {
        if (target is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(target);
        if (string.Equals(Target, target, StringComparison.Ordinal))
            return this;
        return Clone(Domain, Options with { Target = target });
    }

    /// <summary>
    /// Returns a session with the same language tables, contributions, domain and cached
    /// analysis, carrying the workspace's producer-side subscription hooks and async interface
    /// names. Analysis already saw the principal-carrying hooks (the workspace compiler analyzes
    /// with them) and the rest are lowering/emit inputs, so the cached analysis stays valid; the same session is
    /// returned when both sets are unchanged. Only the session already bound to
    /// <paramref name="domain"/> may attach hooks, and it rebinds the same cached analysis.
    /// </summary>
    public DomainSession WithSubscriptionHooks(
        Domain domain,
        IReadOnlyList<SubscriptionHook> hooks,
        IReadOnlySet<string> asyncSubscriptionInterfaces) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(hooks);
        ArgumentNullException.ThrowIfNull(asyncSubscriptionInterfaces);
        var bound = RuntimeAnalysisCache.BoundSession(domain)
            ?? throw new InvalidOperationException(
                $"Domain '{domain.Name}' has no bound session; analyze it before attaching subscription hooks.");
        if (!ReferenceEquals(bound, this))
            throw new InvalidOperationException(
                $"Domain '{domain.Name}' is bound to another session; only that session can attach subscription hooks.");
        if (ReferenceEquals(Options.SubscriptionHooks, hooks)
            && ReferenceEquals(Options.AsyncSubscriptionHookInterfaces, asyncSubscriptionInterfaces))
            return this;
        if (hooks.Count == 0
            && Options.SubscriptionHooks.Count == 0
            && asyncSubscriptionInterfaces.Count == 0
            && Options.AsyncSubscriptionHookInterfaces.Count == 0)
            return this;
        if (RuntimeAnalysisCache.TryGetModule(domain, out _))
            throw new InvalidOperationException(
                $"Domain '{domain.Name}' already has a lowered module; subscription hooks must be attached before lowering.");
        var analysis = RuntimeAnalysisCache.Analysis(domain);
        var updated = Clone(Domain, Options with {
            SubscriptionHooks = hooks,
            AsyncSubscriptionHookInterfaces = asyncSubscriptionInterfaces,
        });
        RuntimeAnalysisCache.Bind(domain, updated, analysis);
        return updated;
    }

    /// <summary>
    /// The one place a session copy is made. Every clone site (a changed domain, a new target)
    /// goes through here so a new session fact cannot be dropped by one of them.
    /// </summary>
    private DomainSession Clone(Domain? domain, SessionOptions options) =>
        new(domain, Extensions, options, Annotations, ExpressionForms, TypeMaps, SessionExtensions,
            Meaning, Artifacts, Analyzers, Contributions, PrimitiveSeeds, ConstraintCompilers,
            ObservedFlows, DiagnosticAllowances, ContractContributions, _explicitTargetTypeSystem);

    /// <summary>The contract the library with <paramref name="libraryId"/> contributed, or null.</summary>
    public ContractContribution? FindContractContribution(string libraryId) =>
        ContractContributions.FirstOrDefault(contribution =>
            string.Equals(contribution.LibraryId, libraryId, StringComparison.Ordinal));

    /// <summary>
    /// Loads libraries for an existing domain's extension ids. Unknown id throws. With no explicit
    /// <paramref name="catalog"/> a domain already bound to a session resolves against that session's
    /// catalog; a never-bound domain falls back to <see cref="LibraryCatalog.Core"/>.
    /// </summary>
    public static DomainSession Open(
        Domain domain,
        LibraryCatalog? catalog = null) {
        ArgumentNullException.ThrowIfNull(domain);
        var resolved = catalog ?? RuntimeAnalysisCache.BoundSession(domain)?.Options.Catalog;
        return ForExtensions(domain.Extensions, resolved ?? LibraryCatalog.Core).WithDomain(domain);
    }

    /// <summary>Loads libraries for explicit extension ids (parse/print/analyze before a domain exists). Unknown id throws.</summary>
    public static DomainSession ForExtensions(
        IReadOnlyList<string> extensions,
        LibraryCatalog? catalog = null) {
        ArgumentNullException.ThrowIfNull(extensions);
        return LibrarySelection.Load(extensions, SessionOptions.Bare(catalog ?? LibraryCatalog.Core));
    }

    /// <summary>Loads the libraries <see cref="LibrarySelection.Resolve"/> selects for <paramref name="documentUses"/>.</summary>
    public static DomainSession Create(IReadOnlyList<string> documentUses, SessionOptions options) {
        ArgumentNullException.ThrowIfNull(options);
        return LibrarySelection.Load(LibrarySelection.Resolve(documentUses, options), options);
    }

    /// <summary>
    /// Parses <paramref name="poly"/> through <paramref name="frontEnd"/> and loads the libraries its
    /// header lists. Unknown id throws; a header refusal throws its positioned error.
    /// </summary>
    public static DomainSession ForSource(
        IFrontEnd frontEnd,
        string poly,
        IReadOnlyList<string> seed,
        LibraryCatalog? catalog = null) {
        ArgumentNullException.ThrowIfNull(frontEnd);
        ArgumentNullException.ThrowIfNull(poly);
        ArgumentNullException.ThrowIfNull(seed);
        return frontEnd.ParseHeader(poly) switch {
            FrontEndDocument document => Create(document.Uses, new SessionOptions(catalog ?? LibraryCatalog.Core, seed)),
            FrontEndFailure failure => throw failure.Error,
        };
    }

    /// <summary>Keeps tables when <c>uses</c> is unchanged; reloads when it changes.</summary>
    public DomainSession WithDomain(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        if (SameExtensions(Extensions, domain.Extensions))
            return Clone(domain, Options);
        var reloaded = LibrarySelection.Load(domain.Extensions, Options);
        return new DomainSession(domain, reloaded.Extensions, Options, reloaded.Annotations, reloaded.ExpressionForms, reloaded.TypeMaps, reloaded.SessionExtensions, reloaded.Meaning, reloaded.Artifacts, reloaded.Analyzers, reloaded.Contributions, reloaded.PrimitiveSeeds, reloaded.ConstraintCompilers, ObservedFlows, DiagnosticAllowances, reloaded.ContractContributions, _explicitTargetTypeSystem);
    }

    /// <summary>The type system the session's analysis decides by: the builder's explicit target, or the domain language
    /// layered on the host catalog's target, else on the neutral CLR system (#998 T4d, T5).</summary>
    public Poly.Introspection.ITypeSystem TargetTypeSystem { get; }

    /// <summary>The host target type system the domain language is layered on: the target beneath the domain
    /// system, or the explicit target when one was supplied. This is the system that spells target words.</summary>
    public Poly.Introspection.ITypeSystem HostTargetTypeSystem =>
        TargetTypeSystem is DomainTypeSystem { Target: { } target } ? target : TargetTypeSystem;

    /// <summary>The spelling the session's target gives the prelude definition a domain word binds; when the target
    /// spells no definition, the session's registered <see cref="IDomainTypeSpelling"/> extension (Storage's registry in
    /// production) supplies it, and only then the word's neutral spelling.</summary>
    internal string TargetSpelling(string domainType) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        if (TypeMaps.TargetSpelling(domainType, HostTargetTypeSystem) is { } spelled)
            return spelled;
        if (SessionExtensions.Of<IDomainTypeSpelling>().FirstOrDefault() is { } speller)
            return speller.Spell(domainType);
        return TypeMaps.Resolve(domainType);
    }

    /// <summary>The prelude definition a domain word binds on this session, or null.</summary>
    internal Poly.Introspection.ITypeDefinition? BindDomainType(string domainType) =>
        (TargetTypeSystem as DomainTypeSystem ?? new DomainTypeSystem(TypeMaps, TargetTypeSystem)).Bind(domainType);

    /// <summary>The type system the lowered operation module is analyzed in: the host target beneath the domain
    /// language layer (the module holds CLR types and lowered Syntax, not domain words).</summary>
    internal Poly.Introspection.ITypeSystem ModuleTypeSystem => TargetTypeSystem.Target ?? TargetTypeSystem;

    // The builder's target, if it named one. A session copy carries this, never the default: the default domain system
    // binds the copy's own words (a reload for other `uses` has other type maps).
    private readonly Poly.Introspection.ITypeSystem? _explicitTargetTypeSystem;

    /// <summary>
    /// Analyzes <paramref name="domain"/> with this session's pipeline (type maps included) and its target type system.
    /// The session is bound before the pipeline so passes that ask the cache for maps
    /// see this compilation, not a second session built from <see cref="LibraryCatalog.Core"/>.
    /// </summary>
    public AnalysisResult Analyze(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        RequireCoreLoaded();
        using var span = PolyTracing.Start("compile.analysis");
        span?.SetTag("domain", domain.Name);
        try {
            RuntimeAnalysisCache.Bind(domain, this);
            var analysis = Analyzer.Analyze(domain, settings: AnalysisSettingsFor());
            RuntimeAnalysisCache.Bind(domain, this, analysis);
            RecordAnalysis(span, domain.Name, analysis, "compile.analysis.pass");
            return analysis;
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    /// <summary>
    /// Analyze without rebinding the cache. Used by the cache itself to avoid
    /// recursion when a fallback session must produce bags.
    /// </summary>
    internal AnalysisResult AnalyzeWithoutBind(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        using var span = PolyTracing.Start("compile.analysis");
        span?.SetTag("domain", domain.Name);
        try {
            var analysis = Analyzer.Analyze(domain, settings: AnalysisSettingsFor());
            RecordAnalysis(span, domain.Name, analysis, "compile.analysis.pass");
            return analysis;
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    private static void RecordAnalysis(Activity? span, string? domain, AnalysisResult analysis, string passSpanName) {
        if (span is null)
            return;
        span.SetTag("passes", analysis.Telemetry.Passes.Count);
        span.SetTag("diagnostics", analysis.Diagnostics.Count);
        if (analysis.HasErrors) {
            var errors = analysis.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
            PolyTracing.RecordError(span, errors == 1 ? "1 error diagnostic" : $"{errors} error diagnostics");
        }
        PolyTracing.EmitPassSpans(
            span,
            passSpanName,
            analysis.Telemetry.Passes.Select(static pass => (pass.PassName, pass.Elapsed)),
            domain);
    }

    private AnalysisSettings AnalysisSettingsFor() => AnalysisSettings.Default.With(TargetTypeSystem);

    /// <summary>
    /// Stage 3: one operation module (type definitions, action bodies,
    /// policy methods, subscription handlers, and OnEntry/OnExit bodies).
    /// Simulate and print consume this result. Only a <see cref="CleanAnalysis"/> reaches it. Throws
    /// <see cref="FormatException"/> when a domain or entity name cannot be part of an
    /// artifact id, and <see cref="InvalidOperationException"/> when two lowered types
    /// would collide (see <c>RegisterTrees</c>).
    /// <para><b>Parity invariant:</b> this lowered module is the single meaning of the domain. The
    /// interpreter host and the printed C# host execute this same module, so they must agree on every
    /// row's success, failure kind/path/guard, exception type and entity state; a divergence is a
    /// lowering or rule bug, never a host-specific allowance. Decision-table agreement, scenario fuzzing
    /// and conversion-boundary agreement exercise that invariant through their public surfaces.</para>
    /// </summary>
    public IReadOnlyList<TypeDefinitionNode> Lower(Domain domain, CleanAnalysis analysis) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        RequireCoreLoaded();
        var (module, catalog) = LowerToCatalog(domain, analysis);
        RegisterCatalogReferenceReport(catalog, domain, LowerProducer);
        return module;
    }

    /// <summary>
    /// Lowers <paramref name="domain"/> into a fresh catalog and returns the module with that
    /// catalog. The session's <see cref="ArtifactCatalog"/> is updated as the last view only.
    /// </summary>
    public (IReadOnlyList<TypeDefinitionNode> Module, ArtifactCatalog Catalog) LowerToCatalog(
        Domain domain, CleanAnalysis analysis) {
        var module = RuntimeAnalysisCache.GetOrLower(domain, this, analysis);
        var catalog = new ArtifactCatalog();
        catalog.AttachTo(this);
        RegisterSourceElements(catalog, domain);
        RegisterTrees(catalog, domain, module);
        RegisterAnalysisReport(catalog, domain, analysis.Result);
        catalog.DeclareType(GeneratedTree.Type, mayPointAt: []);
        catalog.DeclareType(ContributedFile.Type, mayPointAt: [EntityType, ScaffoldingType, GeneratedTree.Type]);
        ArtifactCatalog = catalog;
        return (module, catalog);
    }

    /// <summary>
    /// Registers the domain as a <c>source-domain</c> artifact and each entity as a
    /// <c>source-entity</c> artifact. Tree artifacts point at these so a debugger step
    /// can be traced back to the authored element.
    /// </summary>
    internal static void RegisterSourceElements(ArtifactCatalog catalog, Domain domain) {
        catalog.DeclareType(SourceDomainType, mayPointAt: []);
        catalog.DeclareType(SourceEntityType, mayPointAt: []);
        catalog.Register(new Artifact(
            new ArtifactDescriptor(ArtifactId.Create([domain.Name], SourceDomainType), LowerProducer),
            Payload: domain));
        foreach (var entity in domain.Types.OfType<Entity>()) {
            catalog.Register(new Artifact(
                new ArtifactDescriptor(ArtifactId.Create([domain.Name, entity.Name], SourceEntityType), LowerProducer),
                Payload: entity));
        }
    }

    /// <summary>
    /// Splits the module into one tree per entity (the entity type and its stage enum) and one
    /// scaffolding tree holding everything else (domain enums and value types).
    /// Each tree's payload is a read-only copy of its type definitions. Each entity tree points
    /// at the matching <c>source-entity</c> artifact and the scaffolding tree at <c>source-domain</c>.
    /// A type that two trees would hold, or that the module defines twice (for example an entity
    /// named <c>DomainResult</c>, or entities <c>X</c> and <c>XStage</c>), is refused: the printed
    /// C# would not compile either.
    /// </summary>
    internal static void RegisterTrees(ArtifactCatalog catalog, Domain domain, IReadOnlyList<TypeDefinitionNode> module) {
        catalog.DeclareType(ScaffoldingType, mayPointAt: [SourceDomainType]);
        catalog.DeclareType(EntityType, mayPointAt: [SourceEntityType]);
        var entities = domain.Types.OfType<Entity>().ToList();
        static bool Belongs(TypeDefinitionNode type, Entity entity) =>
            type.Name == entity.Name || type.Name == StageEnumName.Default(entity.Name)
            || DomainModuleLowering.IsActionStateTypeName(entity.Name, type.Name);
        foreach (var type in module) {
            var owners = entities.Where(e => Belongs(type, e)).Select(e => e.Name).ToList();
            if (owners.Count > 1)
                throw new InvalidOperationException(
                    $"Type '{type.Name}' belongs to the trees of entities '{owners[0]}' and '{owners[1]}'.");
        }
        var twice = module
            .GroupBy(t => (t.Name, Arity: t.GenericParameters?.Count ?? 0))
            .FirstOrDefault(g => g.Count() > 1);
        if (twice is not null)
            throw new InvalidOperationException($"The lowered module defines type '{twice.Key.Name}' more than once.");
        foreach (var entity in entities) {
            var trees = module.Where(t => Belongs(t, entity)).ToImmutableArray();
            catalog.Register(new Artifact(
                new ArtifactDescriptor(
                    ArtifactId.Create([domain.Name, entity.Name], EntityType),
                    LowerProducer,
                    [ArtifactId.Create([domain.Name, entity.Name], SourceEntityType)]),
                Payload: trees));
        }
        var scaffolding = module.Where(t => !entities.Any(e => Belongs(t, e))).ToImmutableArray();
        catalog.Register(new Artifact(
            new ArtifactDescriptor(
                ArtifactId.Create([domain.Name], ScaffoldingType),
                LowerProducer,
                [ArtifactId.Create([domain.Name], SourceDomainType)]),
            Payload: scaffolding));
    }

    /// <summary>
    /// Lowers <paramref name="domain"/> under <paramref name="analysis"/> and returns
    /// the <see cref="CompiledDomain"/> for that pair. A second call with the same
    /// domain, domain analysis, and module reference returns the cached object and
    /// does not run VM analysis again.
    /// </summary>
    public CompiledDomain Compile(Domain domain, CleanAnalysis analysis) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        RequireCoreLoaded();
        var module = RuntimeAnalysisCache.GetOrLower(domain, this, analysis);
        return VmAnalysisOf(domain, analysis.Result, module);
    }

    /// <summary>
    /// The VM analysis for this compilation. A hit reuses the stored
    /// <see cref="CompiledDomain"/> and does not call
    /// <see cref="Interpreter.Analyzer"/>. A miss analyzes the lowered module
    /// and keeps that <see cref="CompiledDomain"/>.
    /// </summary>
    private CompiledDomain VmAnalysisOf(
        Domain domain, AnalysisResult analysis, IReadOnlyList<TypeDefinitionNode> module) {
        lock (_vmAnalysisGate) {
            var cached = _compiled;
            if (cached is not null
                && ReferenceEquals(cached.Domain, domain)
                && ReferenceEquals(cached.DomainAnalysis, analysis)
                && ReferenceEquals(cached.Module, module))
                return cached;

            var vm = AnalyzeModule(module, ModuleTypeSystem, domain.Name);
            VmAnalysisCount++;
            _compiled = new CompiledDomain(domain, analysis, module, vm, RuntimeAnalysisCache.Provenance(domain));
            return _compiled;
        }
    }

    /// <summary>
    /// Analyzes a lowered operation module the way the runtime host does: the shared
    /// <c>Poly.Runtime</c> support types (<see cref="RuntimeSupport.Types"/>) are analyzed in
    /// the same unit as the module's own declarations.
    /// </summary>
    public static AnalysisResult AnalyzeModule(IReadOnlyList<TypeDefinitionNode> module, Poly.Introspection.ITypeSystem typeSystem) =>
        AnalyzeModule(module, typeSystem, domain: null);

    internal static AnalysisResult AnalyzeModule(
        IReadOnlyList<TypeDefinitionNode> module, Poly.Introspection.ITypeSystem typeSystem, string? domain) {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(typeSystem);
        using var span = PolyTracing.Start("compile.module_analysis");
        span?.SetTag("module.types", module.Count);
        if (!string.IsNullOrEmpty(domain))
            span?.SetTag("domain", domain);
        try {
            var analysis = Interpreter.Analyzer.Analyze(
                new CompilationUnitNode(["Poly.Runtime"], null, [.. module, .. RuntimeSupport.Types], null),
                settings: AnalysisSettings.Default.With(typeSystem));
            RecordAnalysis(span, domain, analysis, "compile.module_analysis.pass");
            return analysis;
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    /// <summary>
    /// One <c>analysis-report</c> per domain. Each finding carries the id path of the
    /// domain element the diagnostic was reported on. Always registered (empty when
    /// analysis produced no diagnostics) so Lower and Emit catalogs share the type.
    /// </summary>
    private static void RegisterAnalysisReport(ArtifactCatalog catalog, Domain domain, AnalysisResult analysis) {
        catalog.DeclareType(AnalysisReportType, mayPointAt: []);
        DomainElementPath.Paths? paths = null;
        var findings = analysis.Diagnostics
            .Select(d => new AnalysisFinding(
                d.Code,
                d.Severity,
                d.Message,
                (paths ??= DomainElementPath.Index(domain)).Resolve(d.Node),
                d.Node.Location is { Line: > 0, Column: > 0 } location ? location : null))
            .ToArray();
        catalog.Register(new Artifact(
            new ArtifactDescriptor(ArtifactId.Create([domain.Name], AnalysisReportType), "Analyze"),
            Payload: new AnalysisReport(findings)));
    }

    /// <summary>
    /// Maps each dangling or wrong-type catalog reference to an Error finding.
    /// <see cref="AnalysisFinding.ElementPath"/> is the referrer's id path.
    /// </summary>
    internal static IReadOnlyList<AnalysisFinding> CatalogReferenceFindings(ArtifactCatalog catalog) {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.FindDanglingOrWrongType()
            .Select(p => new AnalysisFinding(
                p.Kind.ToString(),
                DiagnosticSeverity.Error,
                $"{p.From} points at {p.Target}",
                p.From.Path))
            .ToArray();
    }

    /// <summary>
    /// One <c>catalog-reference-report</c> per catalog, from
    /// <see cref="ArtifactCatalog.FindDanglingOrWrongType"/>. Always registered
    /// after Lower or Emit has filled the catalog (empty when every reference
    /// resolves).
    /// </summary>
    public static void RegisterCatalogReferenceReport(ArtifactCatalog catalog, Domain domain, string producer) {
        catalog.DeclareType(CatalogReferenceReportType, mayPointAt: []);
        catalog.Register(new Artifact(
            new ArtifactDescriptor(ArtifactId.Create([domain.Name], CatalogReferenceReportType), producer),
            Payload: new AnalysisReport(CatalogReferenceFindings(catalog))));
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> naming the first VM analysis error.
    /// </summary>
    internal static void ThrowIfVmHasErrors(AnalysisResult analysis) {
        ArgumentNullException.ThrowIfNull(analysis);
        if (!analysis.HasErrors)
            return;
        var first = analysis.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
        throw new InvalidOperationException(first?.Message ?? "VM analysis reported errors.");
    }

    private static bool SameExtensions(IReadOnlyList<string> left, IReadOnlyList<string> right) {
        if (left.Count != right.Count)
            return false;
        for (var i = 0; i < left.Count; i++) {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}