using System.Collections.Concurrent;

using Poly.DomainModeling.Libraries.Temporal;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Compile;

/// <summary>A named seed's extension ids, or why the name is not a seed.</summary>
public union SeedResult(ExtensionSeed, SeedFailure);

/// <summary>The extension ids a seed name stands for.</summary>
public sealed record ExtensionSeed(IReadOnlyList<string> Ids);

/// <summary>A blank or unknown seed name.</summary>
public sealed record SeedFailure(ArgumentException Error);

/// <summary>The library an extension id resolves to, or why it does not.</summary>
public union LibraryResolveResult(LibraryLookup, LibraryResolveFailure);

/// <summary>A catalog's library for an extension id.</summary>
public sealed record LibraryLookup(IDomainLibrary Library);

/// <summary>The catalog's refusal for a blank or unknown extension id.</summary>
public sealed record LibraryResolveFailure(InvalidOperationException Error);

/// <summary>
/// Resolves extension ids to libraries. The domain stores ids; the catalog is
/// the door. Unknown id fails closed. Core holds the domain language libraries
/// only; the composition root registers storage, vendor and product libraries.
/// </summary>
public sealed class LibraryCatalog {
    public const string TemporalId = "temporal";

    /// <summary>Authored language ids. Temporal is implicit at Load, not an extension seed.</summary>
    public static readonly IReadOnlyList<string> ProductLanguage = [];

    /// <summary>Names a seed can be looked up by: <c>authoring</c> and <c>language</c>.</summary>
    public static IReadOnlyList<string> SeedNames { get; } = ["authoring", "language"];

    /// <summary>
    /// Looks up a named seed: <c>authoring</c> is this catalog's registered authoring seed (empty
    /// when none is registered), <c>language</c> is <see cref="ProductLanguage"/>. Unknown name
    /// fails closed.
    /// </summary>
    public IReadOnlyList<string> Seed(string name) =>
        TrySeed(name) switch {
            ExtensionSeed seed => seed.Ids,
            SeedFailure failure => throw failure.Error,
        };

    /// <summary>
    /// The failure-returning form of <see cref="Seed"/>: the same <see cref="ArgumentException"/>
    /// for a blank or unknown name instead of throwing it past this entry.
    /// </summary>
    public SeedResult TrySeed(string name) {
        try {
            return new ExtensionSeed(SeedCore(name));
        }
        // LOCAL: the blank/unknown-name refusals unwind to this entry point, which turns them into the
        // failure case; they never cross the public API.
        catch (ArgumentException ex) {
            return new SeedFailure(ex);
        }
    }

    /// <summary>Returns a copy of this catalog with a named seed registered or replaced.</summary>
    public LibraryCatalog WithSeed(string name, IReadOnlyList<string> ids) {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(ids);
        var key = name.Trim().ToLowerInvariant();
        if (key != "authoring")
            throw new ArgumentException(
                $"Seed '{name}' cannot be registered. Only 'authoring' is catalog-registered.", nameof(name));
        var seed = new List<string>(ids.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids) {
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Seed id must be non-empty.", nameof(ids));
            if (!seen.Add(id))
                throw new InvalidOperationException($"Seed '{key}' lists id '{id}' more than once.");
            seed.Add(id);
        }
        var seeds = new Dictionary<string, IReadOnlyList<string>>(_seeds, StringComparer.Ordinal) {
            [key] = seed.ToArray()
        };
        return new LibraryCatalog(_libraries, _unavailable, TargetTypeSystem, seeds, _selectionRules, _artifactContributors);
    }

    private IReadOnlyList<string> SeedCore(string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var key = name.Trim().ToLowerInvariant();
        if (key == "language")
            return ProductLanguage;
        if (key == "authoring")
            return _seeds.TryGetValue("authoring", out var seed) ? seed : [];
        throw new ArgumentException(
            $"Unknown seed '{name}'. Valid values: {string.Join(", ", SeedNames)}.", nameof(name));
    }

    /// <summary>Session for <see cref="ProductLanguage"/>.</summary>
    public DomainSession Language => DomainSession.ForExtensions(ProductLanguage, this);

    /// <summary>Session for this catalog's <c>authoring</c> seed.</summary>
    public DomainSession Authoring => DomainSession.ForExtensions(Seed("authoring"), this);

    private readonly Dictionary<string, IDomainLibrary> _libraries;
    private readonly IReadOnlyDictionary<string, string> _unavailable;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _seeds;
    private readonly IReadOnlyList<ILibrarySelectionRule> _selectionRules;
    private readonly IReadOnlyList<IArtifactContributor> _artifactContributors = [];
    private readonly ConcurrentDictionary<string, Lazy<LibraryProbe>> _probes = new(StringComparer.Ordinal);

    /// <summary>The target type system the host supplies for a session created from this catalog, or null when the
    /// host supplied none (the session then fails closed rather than defaulting to a language).</summary>
    public Poly.Introspection.ITypeSystem? TargetTypeSystem { get; }

    public static LibraryCatalog Core { get; } = new LibraryCatalog()
        .With(new TemporalLibrary());

    /// <summary>
    /// The selection rules the catalog's libraries contribute, first rule per rule type in
    /// catalog order. Selection runs them; core names no pack rule.
    /// </summary>
    internal IReadOnlyList<ILibrarySelectionRule> SelectionRules {
        get {
            var rules = new List<ILibrarySelectionRule>();
            var seen = new HashSet<Type>();
            foreach (var rule in _selectionRules) {
                if (seen.Add(rule.GetType()))
                    rules.Add(rule);
            }
            foreach (var library in _libraries.Values) {
                if (library is not ILibrarySelectionRuleProvider provider)
                    continue;
                foreach (var rule in provider.SelectionRules) {
                    if (seen.Add(rule.GetType()))
                        rules.Add(rule);
                }
            }
            return rules;
        }
    }

    public LibraryCatalog() {
        _libraries = new Dictionary<string, IDomainLibrary>(StringComparer.Ordinal);
        _unavailable = new Dictionary<string, string>(StringComparer.Ordinal);
        _seeds = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        _selectionRules = [];
    }

    private LibraryCatalog(Dictionary<string, IDomainLibrary> libraries, IReadOnlyDictionary<string, string> unavailable,
        Poly.Introspection.ITypeSystem? targetTypeSystem = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? seeds = null,
        IReadOnlyList<ILibrarySelectionRule>? selectionRules = null,
        IReadOnlyList<IArtifactContributor>? artifactContributors = null) {
        _libraries = libraries;
        _unavailable = unavailable;
        TargetTypeSystem = targetTypeSystem;
        _seeds = seeds ?? new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        _selectionRules = selectionRules ?? [];
        _artifactContributors = artifactContributors ?? [];
    }

    /// <summary>The artifact contributors this catalog installs on every session it loads.</summary>
    internal IReadOnlyList<IArtifactContributor> ArtifactContributors => _artifactContributors;

    /// <summary>
    /// Returns a copy of this catalog that installs <paramref name="contributor"/> on every session
    /// loaded from it, without becoming a document <c>uses</c> id. The composition root uses this
    /// for projections that are not selectable libraries (the document export artifacts).
    /// </summary>
    public LibraryCatalog WithArtifactContributor(IArtifactContributor contributor) {
        ArgumentNullException.ThrowIfNull(contributor);
        return new LibraryCatalog(_libraries, _unavailable, TargetTypeSystem, _seeds, _selectionRules,
            [.. _artifactContributors, contributor]);
    }

    /// <summary>
    /// Returns a copy of this catalog with an explicit selection rule. A rule registered here
    /// wins over a library-contributed rule of the same type, so the composition root can bind
    /// a host fact (for example a host vendor) without changing the libraries themselves.
    /// </summary>
    public LibraryCatalog WithSelectionRule(ILibrarySelectionRule rule) {
        ArgumentNullException.ThrowIfNull(rule);
        return new LibraryCatalog(_libraries, _unavailable, TargetTypeSystem, _seeds,
            [.. _selectionRules.Where(existing => existing.GetType() != rule.GetType()), rule],
            _artifactContributors);
    }

    /// <summary>Returns a copy of this catalog with the host's explicit target type system.</summary>
    public LibraryCatalog WithTargetTypeSystem(Poly.Introspection.ITypeSystem targetTypeSystem) {
        ArgumentNullException.ThrowIfNull(targetTypeSystem);
        return new LibraryCatalog(_libraries, _unavailable, targetTypeSystem, _seeds, _selectionRules, _artifactContributors);
    }

    public LibraryCatalog With(IDomainLibrary library) {
        ArgumentNullException.ThrowIfNull(library);
        if (string.IsNullOrWhiteSpace(library.Id))
            throw new ArgumentException("Library id must be non-empty.", nameof(library));
        if (_libraries.ContainsKey(library.Id))
            throw new InvalidOperationException($"Extension '{library.Id}' is already in the catalog.");
        var next = new Dictionary<string, IDomainLibrary>(_libraries, StringComparer.Ordinal) {
            [library.Id] = library
        };
        return new LibraryCatalog(next, _unavailable, TargetTypeSystem, _seeds, _selectionRules, _artifactContributors);
    }

    /// <summary>
    /// Records an id this catalog deliberately does not carry, with the reason a
    /// <c>uses</c> line naming it is refused. The id stays unselectable
    /// (<see cref="Contains"/> is false); only the refusal's wording changes, from
    /// "unknown" to that reason. A selectable id, or a second reason for the same id,
    /// is a programming error.
    /// </summary>
    public LibraryCatalog WithUnavailable(string id, string reason) {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (_libraries.ContainsKey(id))
            throw new InvalidOperationException($"Extension '{id}' is already in the catalog.");
        if (_unavailable.ContainsKey(id))
            throw new InvalidOperationException($"Extension '{id}' already has an unavailable reason.");
        var next = new Dictionary<string, string>(_unavailable, StringComparer.Ordinal) {
            [id] = reason
        };
        return new LibraryCatalog(_libraries, next, TargetTypeSystem, _seeds, _selectionRules, _artifactContributors);
    }

    /// <summary>
    /// The refusal for <paramref name="id"/>, or <see langword="null"/> when the catalog carries it
    /// (the <see cref="TargetError"/> shape): the recorded reason when this catalog knows the id but
    /// does not carry it, otherwise "unknown". <see cref="Resolve"/> throws this text and the compiler
    /// reports it as <c>DSL0002</c>, so the CLI and the MCP harness cannot disagree.
    /// </summary>
    public string? ExtensionError(string id) =>
        Contains(id) ? null
        : _unavailable.TryGetValue(id, out var reason)
            ? $"Domain extension '{id}' is not selectable: {reason}"
            : $"Unknown domain extension '{id}'. Record only ids this catalog can resolve.";

    /// <summary>True when the catalog records <paramref name="id"/> as known but not carried (<see cref="WithUnavailable"/>).</summary>
    public bool IsUnavailable(string id) => id is not null && _unavailable.ContainsKey(id);

    public IDomainLibrary Resolve(string id) =>
        TryResolve(id) switch {
            LibraryLookup library => library.Library,
            LibraryResolveFailure failure => throw failure.Error,
        };

    /// <summary>
    /// The failure-returning form of <see cref="Resolve"/>: the same
    /// <see cref="InvalidOperationException"/> when <paramref name="id"/> is not in the catalog instead
    /// of throwing it past this entry.
    /// </summary>
    public LibraryResolveResult TryResolve(string id) {
        try {
            return new LibraryLookup(ResolveCore(id));
        }
        // LOCAL: the unknown-id refusal unwinds to this entry point, which turns it into the failure
        // case; it never crosses the public API.
        catch (InvalidOperationException ex) {
            return new LibraryResolveFailure(ex);
        }
    }

    private IDomainLibrary ResolveCore(string id) {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!_libraries.TryGetValue(id, out var library))
            throw new InvalidOperationException(ExtensionError(id));
        return library;
    }

    /// <summary>True when this catalog can resolve <paramref name="id"/>.</summary>
    public bool Contains(string id) =>
        id is not null && _libraries.ContainsKey(id);

    /// <summary>
    /// Every extension id this catalog resolves, ordinal-sorted. Reads the
    /// dictionary keys and never probes a library.
    /// </summary>
    public IReadOnlyList<string> KnownIds =>
        _libraries.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Every host target the catalog's libraries declare, ordinal-sorted and
    /// distinct. Probes each library once, as <see cref="Info"/> does.
    /// </summary>
    public IReadOnlyList<string> KnownTargets => SortedDistinct(
        _libraries.Keys.SelectMany(id => Probe(id).Info.HostTargets));

    /// <summary>
    /// Why <paramref name="target"/> is not a host target this catalog declares, or null when it
    /// is one or when there is no target. The one message every host reports: <c>poly</c> as
    /// <c>DSL0005</c>, an MCP host as an <see cref="ArgumentException"/>. Ids are case-sensitive,
    /// and a blank target is an error here, not "no target".
    /// </summary>
    public string? TargetError(string? target) {
        if (target is null)
            return null;
        var known = KnownTargets;
        var blank = string.IsNullOrWhiteSpace(target);
        if (!blank && known.Contains(target, StringComparer.Ordinal))
            return null;
        var list = known.Count == 0
            ? "This catalog declares no host targets."
            : $"Known targets: {string.Join(", ", known)}.";
        if (blank)
            return $"Host target is empty. {list}";
        var near = known.Where(id => string.Equals(id, target, StringComparison.OrdinalIgnoreCase)).ToArray();
        var hint = near.Length == 1 ? $" (ids are case-sensitive; did you mean '{near[0]}'?)" : "";
        return $"Unknown host target '{target}'{hint}. {list}";
    }

    /// <summary>
    /// The library's read-only facts, from one cached
    /// <see cref="IDomainLibrary.Register"/> on a throwaway builder. An unknown id
    /// fails through <see cref="Resolve"/>.
    /// </summary>
    /// <remarks>
    /// The probe loads only this library (no core) and then freezes the builder, so
    /// <see cref="IDomainLibrary.Register"/> must be repeatable on a fresh builder.
    /// A probe exception propagates.
    /// </remarks>
    public LibraryInfo Info(string id) {
        _ = Resolve(id);
        return Probe(id).Info;
    }

    /// <summary>
    /// The catalog ids whose library installs a compiler whose
    /// <see cref="IConstraintCompiler.Applies"/> is true for
    /// <paramref name="constraint"/>, ordinal-sorted. Reports the catalog key, never
    /// the compiler's own <see cref="IConstraintCompiler.LibraryId"/>. A throwing
    /// <c>Applies</c> propagates, and each call returns a fresh list.
    /// </summary>
    public IReadOnlyList<string> ProvidersOf(Constraint constraint) {
        ArgumentNullException.ThrowIfNull(constraint);
        var providers = new List<string>();
        foreach (var id in KnownIds) {
            if (Probe(id).Compilers.Any(compiler => compiler.Applies(constraint)))
                providers.Add(id);
        }
        return providers.ToArray();
    }

    private LibraryProbe Probe(string id) =>
        _probes.GetOrAdd(
            id,
            libraryId => new Lazy<LibraryProbe>(
                () => CreateProbe(libraryId),
                LazyThreadSafetyMode.ExecutionAndPublication)).Value;

    private LibraryProbe CreateProbe(string id) {
        var library = Resolve(id);
        var builder = SessionBuilder.CreateEmpty();
        builder.Load(library);
        var session = builder.Build(SessionOptions.Bare(this));
        return new LibraryProbe(
            new LibraryInfo(
                id,
                library.PrimitiveSeeds,
                SortedDistinct(session.ContractContributions.SelectMany(contribution => contribution.Targets)),
                SortedDistinct(session.ContractContributions.Select(contribution => contribution.Surface.Name))),
            session.ConstraintCompilers);
    }

    private static IReadOnlyList<string> SortedDistinct(IEnumerable<string> values) => values
        .Distinct(StringComparer.Ordinal)
        .OrderBy(value => value, StringComparer.Ordinal)
        .ToArray();
}