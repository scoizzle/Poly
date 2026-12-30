using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Libraries.Temporal;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Meaning;

namespace Poly.DomainModeling.Compile;

/// <summary>
/// Mutable assembly surface for <see cref="IDomainLibrary.Register"/>. Libraries
/// contribute analyzers (the product extension slot), plus type maps / conventions
/// those passes close over. <see cref="Build"/> freezes the result into a
/// <see cref="DomainSession"/>.
/// </summary>
public sealed class SessionBuilder {
    private readonly List<(string LibraryId, string Name, PrimitiveSemantics Semantics)> _primitiveSeeds = [];
    private readonly List<IArtifactContributor> _artifacts = [];
    private readonly List<INodeAnalyzer> _analyzers = [];
    private readonly HashSet<INodeAnalyzer> _coreAnalyzers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _analyzerPassNames = new(StringComparer.Ordinal);
    private readonly List<IConstraintCompiler> _constraintCompilers = [];
    private readonly List<string> _loadedIds = [];
    private readonly HashSet<string> _loadedIdSet = new(StringComparer.Ordinal);
    private readonly List<StageContribution> _contributions = [];
    private readonly HashSet<(PipelineStage Stage, string LibraryId)> _contributionKeys = [];
    private readonly List<ContractContribution> _contracts = [];
    private string? _registeringLibraryId;
    private IReadOnlyList<ObservedFlow> _observedFlows = [];
    private IReadOnlyList<DiagnosticAllowance> _diagnosticAllowances = [];

    public AnnotationRegistry Annotations { get; } = new();
    public ExpressionFormRegistry ExpressionForms { get; } = new();
    public DomainTypeMap TypeMaps { get; } = new();
    /// <summary>Neutral library-contributed session extensions (see <see cref="SessionExtensionRegistry"/>).</summary>
    public SessionExtensionRegistry SessionExtensions { get; } = new();
    public IReadOnlyList<StageContribution> Contributions => _contributions;
    public IReadOnlyList<ContractContribution> Contracts => _contracts;
    public ExpressionMeaning Meaning { get; } = new();

    /// <summary>Copies the platform's reader found already bound by <see cref="WithObservedFlows"/>.</summary>
    public IReadOnlyList<ObservedFlow> ObservedFlows => _observedFlows;

    /// <summary>Allowances bound by <see cref="WithDiagnosticAllowances"/>.</summary>
    public IReadOnlyList<DiagnosticAllowance> DiagnosticAllowances => _diagnosticAllowances;

    /// <summary>
    /// Binds the copies the platform's reader found. Analysis checks each one with the assign
    /// checks. A null element or a repeated source and target pair throws.
    /// </summary>
    public SessionBuilder WithObservedFlows(IReadOnlyList<ObservedFlow>? flows) {
        if (flows is not null && flows.Any(flow => flow is null))
            throw new ArgumentException("Observed flows must not contain null.", nameof(flows));
        var copy = flows is null ? [] : flows.ToArray();
        var seen = new HashSet<ObservedFlow>();
        foreach (var flow in copy) {
            if (!seen.Add(flow))
                throw new ArgumentException(
                    $"Observed flow '{flow.SourcePath}' -> '{flow.TargetPath}' is bound more than once.", nameof(flows));
        }
        _observedFlows = copy;
        return this;
    }

    /// <summary>
    /// Binds the acknowledgements of the diagnostics those flow checks emit. A null element throws.
    /// Whether an allowance matches is decided at analysis, not here.
    /// </summary>
    public SessionBuilder WithDiagnosticAllowances(IReadOnlyList<DiagnosticAllowance>? allowances) {
        if (allowances is not null && allowances.Any(allowance => allowance is null))
            throw new ArgumentException("Diagnostic allowances must not contain null.", nameof(allowances));
        _diagnosticAllowances = allowances is null ? [] : allowances.ToArray();
        return this;
    }

    /// <summary>
    /// Records one library's entry into <paramref name="stage"/>, once per stage and library.
    /// Load, analyzer, and constraint-compiler registration are the write sites. Analyzer and
    /// compiler registration attribute themselves to the library whose
    /// <see cref="IDomainLibrary.Register"/> is running; a call made outside <see cref="Load"/>
    /// or <see cref="LoadCore"/> (for example a storage facet library calling its register
    /// method directly) has no registering library and records no contribution.
    /// </summary>
    internal SessionBuilder AddContribution(PipelineStage stage, string libraryId) {
        if (string.IsNullOrWhiteSpace(libraryId))
            throw new ArgumentException("Library id must be non-empty.", nameof(libraryId));
        if (_contributionKeys.Add((stage, libraryId)))
            _contributions.Add(new StageContribution(stage, libraryId));
        return this;
    }

    /// <summary>No extensions loaded.</summary>
    public static SessionBuilder CreateEmpty() => new();

    /// <summary>
    /// Loads <paramref name="library"/> as an authored extension. Duplicate
    /// <see cref="IDomainLibrary.Id"/> fails closed.
    /// </summary>
    public SessionBuilder Load(IDomainLibrary library) {
        Register(library);
        _loadedIds.Add(library.Id);
        foreach (var (name, semantics) in library.PrimitiveSeeds)
            _primitiveSeeds.Add((library.Id, name, semantics));
        return this;
    }

    /// <summary>
    /// Loads <see cref="CoreLibrary"/> at <see cref="PipelineStage.Load"/>. Core is
    /// implicit, so it is not recorded in the session's authored extension ids.
    /// </summary>
    public SessionBuilder LoadCore() {
        Register(new CoreLibrary());
        return this;
    }

    /// <summary>
    /// Loads <see cref="TemporalLibrary"/> at <see cref="PipelineStage.Load"/>
    /// without recording <c>temporal</c> as an authored extension id.
    /// </summary>
    public SessionBuilder LoadTemporal() {
        var library = new TemporalLibrary();
        Register(library);
        foreach (var (name, semantics) in library.PrimitiveSeeds)
            _primitiveSeeds.Add((library.Id, name, semantics));
        return this;
    }

    private void Register(IDomainLibrary library) {
        ArgumentNullException.ThrowIfNull(library);
        if (string.IsNullOrWhiteSpace(library.Id))
            throw new ArgumentException("Library id must be non-empty.", nameof(library));
        if (!_loadedIdSet.Add(library.Id))
            throw new InvalidOperationException($"A library with id '{library.Id}' is already loaded.");
        AddContribution(PipelineStage.Load, library.Id);
        var previousLibraryId = _registeringLibraryId;
        _registeringLibraryId = library.Id;
        try {
            library.Register(this);
        }
        finally {
            _registeringLibraryId = previousLibraryId;
        }
    }

    public SessionBuilder AddArtifactContributor(IArtifactContributor contributor) {
        ArgumentNullException.ThrowIfNull(contributor);
        _artifacts.Add(contributor);
        return this;
    }

    /// <summary>
    /// Appends an analyzer to the pipeline. Duplicate
    /// <see cref="INodeAnalyzer.PassName"/> fails closed. Libraries do not splice
    /// the middle of the pipeline.
    /// </summary>
    public SessionBuilder AddAnalyzer(INodeAnalyzer analyzer) {
        ArgumentNullException.ThrowIfNull(analyzer);
        if (string.IsNullOrWhiteSpace(analyzer.PassName))
            throw new ArgumentException("Analyzer PassName must be non-empty.", nameof(analyzer));
        if (!_analyzerPassNames.Add(analyzer.PassName))
            throw new InvalidOperationException(
                $"An analyzer with pass name '{analyzer.PassName}' is already registered.");
        _analyzers.Add(analyzer);
        if (string.Equals(_registeringLibraryId, CoreLibrary.CoreId, StringComparison.Ordinal))
            _coreAnalyzers.Add(analyzer);
        if (_registeringLibraryId is not null)
            AddContribution(PipelineStage.Analyze, _registeringLibraryId);
        return this;
    }

    /// <summary>
    /// Records a compiler for constraints that produce AST and implied
    /// parameters. Two compilers from the same library and CLR type fail closed.
    /// Which constraint they own is decided by <see cref="IConstraintCompiler.Applies"/>.
    /// </summary>
    public SessionBuilder AddConstraintCompiler(IConstraintCompiler compiler) {
        ArgumentNullException.ThrowIfNull(compiler);
        if (string.IsNullOrWhiteSpace(compiler.LibraryId))
            throw new ArgumentException("Library id must be non-empty.", nameof(compiler));
        if (_constraintCompilers.Any(existing =>
                string.Equals(existing.LibraryId, compiler.LibraryId, StringComparison.Ordinal)
                && existing.GetType() == compiler.GetType()))
            throw new InvalidOperationException(
                $"Library '{compiler.LibraryId}' already registered constraint compiler '{compiler.GetType().Name}'.");
        _constraintCompilers.Add(compiler);
        if (_registeringLibraryId is not null)
            AddContribution(PipelineStage.Lower, _registeringLibraryId);
        return this;
    }

    /// <summary>
    /// Contributes one library's contract surface and, optionally, the legacy AST factory per
    /// endpoint (never spliced or executed after operation <c>bind</c> removal). Only a running
    /// <see cref="IDomainLibrary.Register"/> may call this: the contribution is attributed to that
    /// library, and a second contributor for the same contract name fails closed (one contributor per surface).
    /// </summary>
    /// <param name="surface">The exported surface. Its version is the package's, never a caller pin.</param>
    /// <param name="bodies">
    /// Legacy endpoint name to a factory that builds a body. Lower no longer splices or executes it;
    /// boundary analysis may call it for the #425 postcondition check. It is never run at Load.
    /// </param>
    /// <param name="targets">
    /// Host targets this package is for (<c>posix</c>, <c>windows</c>). Empty declares no
    /// platform constraint. Analysis compares this with the host's target; <c>uses</c> never
    /// chooses or implies one.
    /// </param>
    public SessionBuilder AddContract(
        ImportedContract surface,
        IReadOnlyDictionary<string, Func<Block>>? bodies = null,
        IReadOnlyList<string>? targets = null) {
        ArgumentNullException.ThrowIfNull(surface);
        if (_registeringLibraryId is null)
            throw new InvalidOperationException(
                "A contract contribution is made from IDomainLibrary.Register so it can be attributed to its library.");
        if (string.IsNullOrWhiteSpace(surface.Name))
            throw new ArgumentException("Contract name must be non-empty.", nameof(surface));

        var existing = _contracts.FirstOrDefault(contribution =>
            string.Equals(contribution.Surface.Name, surface.Name, StringComparison.Ordinal));
        if (existing is not null)
            throw new InvalidOperationException(
                $"Contract '{surface.Name}' is already contributed by library '{existing.LibraryId}'. One contributor.");

        var duplicateEndpoint = surface.Endpoints
            .GroupBy(endpoint => endpoint.Name, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateEndpoint is not null)
            throw new InvalidOperationException(
                $"Contract '{surface.Name}' declares endpoint '{duplicateEndpoint.Key}' more than once.");

        var bodyMap = bodies ?? new Dictionary<string, Func<Block>>(StringComparer.Ordinal);
        foreach (var (endpointName, body) in bodyMap) {
            if (body is null)
                throw new ArgumentException(
                    $"Contract '{surface.Name}' body for endpoint '{endpointName}' must not be null.", nameof(bodies));
            if (!surface.Endpoints.Any(endpoint =>
                    string.Equals(endpoint.Name, endpointName, StringComparison.Ordinal)))
                throw new InvalidOperationException(
                    $"Contract '{surface.Name}' has no endpoint '{endpointName}' for the contributed body.");
        }

        var targetIds = targets ?? [];
        foreach (var target in targetIds) {
            if (string.IsNullOrWhiteSpace(target))
                throw new ArgumentException(
                    $"Contract '{surface.Name}' declares a blank host target.", nameof(targets));
        }
        if (targetIds.Distinct(StringComparer.Ordinal).Count() != targetIds.Count)
            throw new ArgumentException(
                $"Contract '{surface.Name}' declares a host target more than once.", nameof(targets));

        _contracts.Add(new ContractContribution(_registeringLibraryId, surface, bodyMap) {
            Targets = [.. targetIds],
        });
        return this;
    }

    /// <summary>The type system the session's analysis decides operators and conversions by (#998 T4d). A session needs
    /// an explicit target: the builder's or the options' catalog's; with neither, building fails closed.</summary>
    public SessionBuilder WithTargetTypeSystem(Poly.Introspection.ITypeSystem system) {
        ArgumentNullException.ThrowIfNull(system);
        _targetTypeSystem = system;
        return this;
    }

    private Poly.Introspection.ITypeSystem? _targetTypeSystem;
    private Poly.Introspection.ITypeSystem? _hostTargetTypeSystem;

    /// <summary>The target type system this session will decide by, when one was supplied before build.</summary>
    public Poly.Introspection.ITypeSystem? TargetTypeSystem => _targetTypeSystem ?? _hostTargetTypeSystem;

    /// <summary>Supplies the host language target the domain language layers on when no explicit full target was set.</summary>
    internal SessionBuilder WithHostTargetTypeSystem(Poly.Introspection.ITypeSystem system) {
        ArgumentNullException.ThrowIfNull(system);
        _hostTargetTypeSystem = system;
        return this;
    }

    /// <summary>Freezes the loaded libraries into a session.</summary>
    public DomainSession Build(Domain? domain = null) =>
        Build(SessionOptions.Bare(LibraryCatalog.Core), domain);

    /// <summary>Freezes the loaded libraries into a session that remembers <paramref name="options"/>.</summary>
    internal DomainSession Build(SessionOptions options, Domain? domain = null) {
        ArgumentNullException.ThrowIfNull(options);
        if (_hostTargetTypeSystem is not null)
            options = options with { TargetTypeSystem = _hostTargetTypeSystem };
        var annotations = new AnnotationRegistry(Annotations);
        var expressionForms = new ExpressionFormRegistry(ExpressionForms);
        annotations.Freeze();
        expressionForms.Freeze();
        var sessionExtensions = SessionExtensions.Clone();
        sessionExtensions.Freeze();
        var analyzers = ValidateAndOrderAnalyzers(_analyzers, _coreAnalyzers);
        return new DomainSession(
            domain,
            _loadedIds.ToArray(),
            options,
            annotations,
            expressionForms,
            TypeMaps.Clone(),
            sessionExtensions,
            Meaning,
            _artifacts,
            analyzers,
            _contributions.ToArray(),
            _primitiveSeeds,
            _constraintCompilers.ToArray(),
            _observedFlows,
            _diagnosticAllowances,
            _contracts.ToArray(),
            _targetTypeSystem);
    }

    private static IReadOnlyList<INodeAnalyzer> ValidateAndOrderAnalyzers(
        IReadOnlyList<INodeAnalyzer> registered,
        IReadOnlySet<INodeAnalyzer> coreAnalyzers) {
        ValidateUniqueProduces(registered);

        var core = registered.Where(coreAnalyzers.Contains).ToList();
        var tail = registered.Where(analyzer => !coreAnalyzers.Contains(analyzer)).ToList();

        var hasCore = core.Count > 0;
        var coreProduced = new HashSet<Type>();
        foreach (var pass in core) {
            foreach (var required in pass.Requires) {
                if (!coreProduced.Contains(required)) {
                    throw new InvalidOperationException(
                        $"Analyzer pass '{pass.PassName}' requires metadata '{required.Name}' but no earlier core pass produces it.");
                }
            }
            foreach (var produced in pass.Produces)
                coreProduced.Add(produced);
        }

        var tailProducers = new Dictionary<Type, int>();
        for (var i = 0; i < tail.Count; i++) {
            foreach (var produced in tail[i].Produces)
                tailProducers[produced] = i;
        }

        var dependencies = new List<HashSet<int>>(tail.Count);
        for (var i = 0; i < tail.Count; i++) {
            var requiredByPass = new HashSet<int>();
            foreach (var required in tail[i].Requires) {
                if (coreProduced.Contains(required))
                    continue;
                if (!tailProducers.TryGetValue(required, out var producer)) {
                    // A library-only session (no core loaded) exists for language tables, type maps and
                    // the catalog probe; it cannot analyze, so core contract bags are not expected yet.
                    if (!hasCore)
                        continue;
                    throw new InvalidOperationException(
                        $"Analyzer pass '{tail[i].PassName}' requires metadata '{required.Name}' but no pass produces it.");
                }
                if (producer == i) {
                    throw new InvalidOperationException(
                        $"Analyzer pass '{tail[i].PassName}' requires metadata '{required.Name}' that it produces itself; a pass cannot depend on its own output.");
                }
                requiredByPass.Add(producer);
            }
            dependencies.Add(requiredByPass);
        }

        var remaining = new HashSet<int>(Enumerable.Range(0, tail.Count));
        var orderedTail = new List<INodeAnalyzer>(tail.Count);
        while (remaining.Count > 0) {
            var pick = -1;
            for (var i = 0; i < tail.Count; i++) {
                if (remaining.Contains(i) && dependencies[i].All(dependency => !remaining.Contains(dependency))) {
                    pick = i;
                    break;
                }
            }
            if (pick < 0) {
                var cycle = remaining.OrderBy(i => i).Select(i => tail[i].PassName).ToList();
                throw new InvalidOperationException(
                    $"Analyzer dependency cycle among library passes: {string.Join(" -> ", cycle)}.");
            }
            remaining.Remove(pick);
            orderedTail.Add(tail[pick]);
        }

        var ordered = new List<INodeAnalyzer>(core.Count + orderedTail.Count);
        ordered.AddRange(core);
        ordered.AddRange(orderedTail);
        return ordered;
    }

    private static void ValidateUniqueProduces(IReadOnlyList<INodeAnalyzer> analyzers) {
        var owners = new Dictionary<Type, string>();
        foreach (var analyzer in analyzers) {
            foreach (var type in analyzer.Produces) {
                ArgumentNullException.ThrowIfNull(type);
                if (!owners.TryAdd(type, analyzer.PassName)) {
                    throw new InvalidOperationException(
                        $"Metadata '{type.Name}' is produced by both '{owners[type]}' and " +
                        $"'{analyzer.PassName}'; a later pass cannot shadow metadata.");
                }
            }
        }
    }
}